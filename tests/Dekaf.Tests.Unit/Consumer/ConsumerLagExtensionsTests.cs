using Dekaf.Consumer;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class ConsumerLagExtensionsTests
{
    private static readonly TopicPartition s_partition = new("events", 3);

    [Test]
    public void WithoutLagCapability_BothOperationsThrowAtInvocation()
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>>();

        Assert.Throws<NotSupportedException>(() => _ = consumer.GetCurrentLag(s_partition));
        Assert.Throws<NotSupportedException>(() => _ = consumer.QueryCurrentLagAsync(s_partition));
    }

    [Test]
    [Arguments(null)]
    [Arguments(42L)]
    public async Task GetCurrentLag_ForwardsPartitionAndReturnsLag(long? expected)
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>, IConsumerLag>();
        var lag = (IConsumerLag)consumer;
        lag.GetCurrentLag(s_partition).Returns(expected);

        long? actual = consumer.GetCurrentLag(s_partition);

        lag.Received(1).GetCurrentLag(s_partition);
        await Assert.That(lag.ReceivedCalls()).HasSingleItem();
        await Assert.That(actual).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null)]
    [Arguments(42L)]
    public async Task QueryCurrentLagAsync_ForwardsPartitionAndTokenAndReturnsLag(long? expected)
    {
        using var cancellation = new CancellationTokenSource();
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>, IConsumerLag>();
        var lag = (IConsumerLag)consumer;
        lag.QueryCurrentLagAsync(s_partition, cancellation.Token).Returns(expected);

        long? actual = await consumer.QueryCurrentLagAsync(s_partition, cancellation.Token);

        await lag.Received(1).QueryCurrentLagAsync(s_partition, cancellation.Token);
        await Assert.That(lag.ReceivedCalls()).HasSingleItem();
        await Assert.That(actual).IsEqualTo(expected);
    }

    [Test]
    public async Task NullConsumer_BothOperationsRejectConsumerAtInvocation()
    {
        IKafkaConsumer<string, string> consumer = null!;

        ArgumentNullException cached = Assert.Throws<ArgumentNullException>(() => _ = consumer.GetCurrentLag(s_partition));
        ArgumentNullException query = Assert.Throws<ArgumentNullException>(() => _ = consumer.QueryCurrentLagAsync(s_partition));

        await Assert.That(cached.ParamName).IsEqualTo("consumer");
        await Assert.That(query.ParamName).IsEqualTo("consumer");
    }
}
