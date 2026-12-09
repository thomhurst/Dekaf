using System.Reflection;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Builder;

/// <summary>
/// The builders store these durations as whole milliseconds, so a positive value under one
/// millisecond must be rejected instead of becoming 0.
/// </summary>
public sealed class BuilderMillisecondTimeoutTests
{
    private static readonly TimeSpan[] s_outOfRange =
    [
        TimeSpan.FromMilliseconds(-1),
        TimeSpan.FromTicks(-1),
        TimeSpan.FromTicks(1),
        TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond - 1),
        TimeSpan.FromMilliseconds((double)int.MaxValue + 1)
    ];

    [Test]
    public async Task RequiredDurations_OutsideMillisecondRange_Throw()
    {
        ProducerBuilder<string, string> producer = Kafka.CreateProducer<string, string>();
        ConsumerBuilder<string, string> consumer = Kafka.CreateConsumer<string, string>();
        var client = new KafkaClientBuilder();
        var admin = new AdminClientBuilder();

        foreach (TimeSpan value in s_outOfRange.Append(TimeSpan.Zero))
        {
            await Assert.That(() => producer.WithMaxBlock(value)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => producer.WithTransactionTimeout(value)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => producer.WithDeliveryTimeout(value)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => producer.WithRequestTimeout(value)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => producer.WithResponseTimeout(value)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => consumer.WithFetchMaxWait(value)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => consumer.WithHeartbeatInterval(value)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => client.WithRequestTimeout(value)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => admin.WithRequestTimeout(value)).Throws<ArgumentOutOfRangeException>();
        }
    }

    [Test]
    public async Task DurationsThatAllowZero_OutsideMillisecondRange_Throw()
    {
        ProducerBuilder<string, string> producer = Kafka.CreateProducer<string, string>();

        foreach (TimeSpan value in s_outOfRange)
        {
            await Assert.That(() => producer.WithDeliveryLatencyTarget(value)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => producer.WithPartitionerAvailabilityTimeout(value)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => producer.WithTopicMetadataPropagationTimeout(value)).Throws<ArgumentOutOfRangeException>();
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(int.MaxValue)]
    public async Task Producer_ValidBoundary_SetsOptions(int milliseconds)
    {
        var value = TimeSpan.FromMilliseconds(milliseconds);
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMaxBlock(value)
            .WithTransactionTimeout(value)
            .WithDeliveryTimeout(value)
            .WithRequestTimeout(value)
            .WithResponseTimeout(value)
            .Build();

        ProducerOptions options = GetOptions<ProducerOptions>(producer);
        await Assert.That(options.MaxBlockMs).IsEqualTo(milliseconds);
        await Assert.That(options.TransactionTimeoutMs).IsEqualTo(milliseconds);
        await Assert.That(options.DeliveryTimeoutMs).IsEqualTo(milliseconds);
        await Assert.That(options.RequestTimeoutMs).IsEqualTo(milliseconds);
        await Assert.That(options.ResponseTimeoutMs).IsEqualTo(milliseconds);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(int.MaxValue)]
    public async Task Producer_DurationsThatAllowZero_ValidBoundary_SetsOptions(int milliseconds)
    {
        var value = TimeSpan.FromMilliseconds(milliseconds);
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithDeliveryLatencyTarget(value)
            .WithPartitionerAvailabilityTimeout(value)
            .WithTopicMetadataPropagationTimeout(value)
            .Build();

        ProducerOptions options = GetOptions<ProducerOptions>(producer);
        await Assert.That(options.DeliveryLatencyTargetMs).IsEqualTo(milliseconds);
        await Assert.That(options.PartitionerAvailabilityTimeoutMs).IsEqualTo(milliseconds);
        await Assert.That(options.TopicMetadataPropagationTimeoutMs).IsEqualTo(milliseconds);
    }

    [Test]
    [Arguments(1)]
    [Arguments(int.MaxValue)]
    public async Task Consumer_ValidBoundary_SetsOptions(int milliseconds)
    {
        var value = TimeSpan.FromMilliseconds(milliseconds);
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithFetchMaxWait(value)
            .WithHeartbeatInterval(value)
            .Build();

        ConsumerOptions options = GetOptions<ConsumerOptions>(consumer);
        await Assert.That(options.FetchMaxWaitMs).IsEqualTo(milliseconds);
        await Assert.That(options.HeartbeatIntervalMs).IsEqualTo(milliseconds);
    }

    [Test]
    [Arguments(1)]
    [Arguments(int.MaxValue)]
    public async Task KafkaClient_ValidBoundary_SetsRequestTimeout(int milliseconds)
    {
        await using KafkaClient client = new KafkaClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .WithRequestTimeout(TimeSpan.FromMilliseconds(milliseconds))
            .Build();

        // A producer without its own request timeout inherits the client's.
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();

        await Assert.That(GetOptions<ProducerOptions>(producer).RequestTimeoutMs).IsEqualTo(milliseconds);
    }

    [Test]
    [Arguments(1)]
    [Arguments(int.MaxValue)]
    public async Task AdminClient_ValidBoundary_SetsRequestTimeout(int milliseconds)
    {
        await using IAdminClient admin = new AdminClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .WithRequestTimeout(TimeSpan.FromMilliseconds(milliseconds))
            .Build();

        await Assert.That(GetOptions<AdminClientOptions>(admin).RequestTimeoutMs).IsEqualTo(milliseconds);
    }

    private static TOptions GetOptions<TOptions>(object client)
    {
        FieldInfo field = client.GetType().GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Could not find _options on {client.GetType()}");
        return (TOptions)field.GetValue(client)!;
    }
}
