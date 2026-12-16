using Dekaf.Consumer;

namespace Dekaf.Tests.Unit.Consumer;

public sealed partial class PartitionedConsumerRuntimeTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StoreOffsets_CustomBatchStore_ArrayOrSpanForwardsOneSpan(bool useSpan)
    {
        await using var consumer = new RecordingBatchConsumer();
        TopicPartitionOffset[] expected = CreateBatchOffsets();

        StoreArrayOrSpan(consumer, [.. expected], useSpan);

        await Assert.That(consumer.SpanCalls).IsEqualTo(1);
        await Assert.That(consumer.GenericCalls).IsEqualTo(0);
        await AssertForwardedBatchAsync(consumer, expected);
    }

    [Test]
    public async Task StoreOffsets_CustomBatchStore_ForwardsStructListWithOriginalType()
    {
        await using var implementation = new RecordingBatchConsumer();
        IKafkaConsumer<string, string> consumer = implementation;
        TopicPartitionOffset[] expected = CreateBatchOffsets();

        consumer.StoreOffsets(new StructOffsetList([.. expected]));

        await Assert.That(implementation.SpanCalls).IsEqualTo(0);
        await Assert.That(implementation.GenericCalls).IsEqualTo(1);
        await Assert.That(implementation.CollectionType).IsEqualTo(typeof(StructOffsetList));
        await AssertForwardedBatchAsync(implementation, expected);
    }

    private static TopicPartitionOffset[] CreateBatchOffsets()
    {
        return
        [
            new("topic-a", 0, 20, 3),
            new("topic-a", 1, 30, 5),
            new("topic-a", 0, 10, 4)
        ];
    }

    private static async Task AssertForwardedBatchAsync(RecordingBatchConsumer consumer, TopicPartitionOffset[] expected)
    {
        await Assert.That(consumer.SingleCalls).IsEqualTo(0);
        await Assert.That(consumer.Batch.Length).IsEqualTo(expected.Length);

        for (int index = 0; index < expected.Length; index++)
        {
            await Assert.That(consumer.Batch[index]).IsEqualTo(expected[index]);
        }
    }

    private sealed class RecordingBatchConsumer : TestConsumer, IKafkaConsumer<string, string>, IConsumerBatchOffsetStore
    {
        public int SingleCalls
        {
            get; private set;
        }

        public int SpanCalls
        {
            get; private set;
        }

        public int GenericCalls
        {
            get; private set;
        }

        public Type? CollectionType
        {
            get; private set;
        }

        public TopicPartitionOffset[] Batch
        {
            get; private set;
        } = [];

        void IKafkaConsumer<string, string>.StoreOffset(ConsumeResult<string, string> result)
        {
            SingleCalls++;
        }

        void IKafkaConsumer<string, string>.StoreOffset(TopicPartitionOffset offset)
        {
            SingleCalls++;
        }

        public void StoreOffsets(ReadOnlySpan<TopicPartitionOffset> offsets)
        {
            SpanCalls++;
            Batch = offsets.ToArray();
        }

        public void StoreOffsets<TOffsets>(TOffsets offsets)
            where TOffsets : IReadOnlyList<TopicPartitionOffset>
        {
            GenericCalls++;
            CollectionType = typeof(TOffsets);
            Batch = [.. offsets];
        }
    }
}
