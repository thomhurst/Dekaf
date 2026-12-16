using Dekaf.Consumer;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class BoundedConsumerExtensionsTests
{
    private static readonly TopicPartition s_partition = new("events", 3);

    [Test]
    public void WithoutBoundedConsumption_BothOperationsThrowAtInvocation()
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>>();

        Assert.Throws<NotSupportedException>(() => _ = consumer.ConsumeSnapshotAsync());
        Assert.Throws<NotSupportedException>(() => _ = consumer.SeekToTailAsync(s_partition, 5));
    }

    [Test]
    public async Task ConsumeSnapshotAsync_CustomConsumer_ForwardsTokenAndReturnsRecords()
    {
        using var cancellation = new CancellationTokenSource();
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>, IBoundedKafkaConsumer<string, string>>();
        var bounded = (IBoundedKafkaConsumer<string, string>)consumer;
        ConsumeResult<string, string>[] records = [Record(12), Record(15)];
        bounded.ConsumeSnapshotAsync(cancellation.Token).Returns(records.ToAsyncEnumerable());

        ConsumeResult<string, string>[] actual = await consumer.ConsumeSnapshotAsync(cancellation.Token).ToArrayAsync();

        _ = bounded.Received(1).ConsumeSnapshotAsync(cancellation.Token);
        await Assert.That(actual).IsEquivalentTo(records);
    }

    [Test]
    public async Task SeekToTailAsync_CustomConsumer_ForwardsPartitionCountAndToken()
    {
        using var cancellation = new CancellationTokenSource();
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>, IBoundedKafkaConsumer<string, string>>();
        var bounded = (IBoundedKafkaConsumer<string, string>)consumer;
        var expected = new TopicPartitionOffset("events", 3, 42);
        bounded.SeekToTailAsync(s_partition, 5, cancellation.Token).Returns(expected);

        TopicPartitionOffset actual = await consumer.SeekToTailAsync(s_partition, 5, cancellation.Token);

        await bounded.Received(1).SeekToTailAsync(s_partition, 5, cancellation.Token);
        await Assert.That(actual).IsEqualTo(expected);
    }

    [Test]
    public async Task NullConsumer_BothOperationsThrowArgumentNullException()
    {
        IKafkaConsumer<string, string> consumer = null!;

        ArgumentNullException snapshot = Assert.Throws<ArgumentNullException>(() => _ = consumer.ConsumeSnapshotAsync());
        ArgumentNullException seek = Assert.Throws<ArgumentNullException>(() => _ = consumer.SeekToTailAsync(s_partition, 5));

        await Assert.That(snapshot.ParamName).IsEqualTo("consumer");
        await Assert.That(seek.ParamName).IsEqualTo("consumer");
    }

    private static ConsumeResult<string, string> Record(long offset)
    {
        return new ConsumeResult<string, string>(
            s_partition.Topic, s_partition.Partition, offset,
            keyData: default, isKeyNull: true, valueData: default, isValueNull: true,
            headers: null, timestampMs: 0, timestampType: default, leaderEpoch: null,
            keyDeserializer: null, valueDeserializer: null);
    }
}
