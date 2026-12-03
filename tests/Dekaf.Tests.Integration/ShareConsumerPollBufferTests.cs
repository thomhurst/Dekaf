using System.Buffers.Binary;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Integration;

[Category("ShareConsumer")]
[SupportsKafka(420)]
public class ShareConsumerPollBufferTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, false, false)]
    [Arguments(true, true, false)]
    [Arguments(false, false, true)]
    [Arguments(true, false, true)]
    public async Task OversizedBatches_DeliverEveryRecordWithoutReacquisition(
        bool prepared, bool restartEnumeration, bool useDefaultPollLimit)
    {
        int messageCount = useDefaultPollLimit ? 2048 : 256;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string groupId = $"share-buffer-{Guid.NewGuid():N}";
        await using IKafkaProducer<int, byte[]> producer = await Kafka.CreateProducer<int, byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLinger(TimeSpan.FromMinutes(1)).WithBatchSize(1024 * 1024).BuildAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        for (int index = 0; index < messageCount; index++)
        {
            byte[] payload = new byte[32];
            payload.AsSpan().Fill((byte)index);
            BinaryPrimitives.WriteInt32LittleEndian(payload, index);
            await producer.FireAsync(new ProducerMessage<int, byte[]>
            {
                Topic = topic,
                Partition = index % 2,
                Key = index,
                Value = payload,
                Headers = Headers.Create("identity", payload)
            });
        }
        // Flush the accumulated batches explicitly; no timer determines their size.
        await producer.FlushAsync(timeout.Token);

        ShareConsumerBuilder<int, ReadOnlyMemory<byte>> consumerBuilder = Kafka.CreateShareConsumer<int, ReadOnlyMemory<byte>>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(prepared ? new ReadyBorrowedDeserializer() : Serializers.RawBytes)
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit);
        if (!useDefaultPollLimit)
        {
            consumerBuilder.WithMaxPollRecords(2);
        }

        await using IKafkaShareConsumer<int, ReadOnlyMemory<byte>> consumer = await consumerBuilder.BuildAsync(timeout.Token);
        consumer.Subscribe(topic);
        var received = new HashSet<int>();
        await using (IAsyncEnumerator<ShareConsumeResult<int, ReadOnlyMemory<byte>>> poll = consumer.PollAsync(timeout.Token).GetAsyncEnumerator())
        {
            await Assert.That(await poll.MoveNextAsync()).IsTrue();
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            ShareConsumeResult<int, ReadOnlyMemory<byte>> firstRecord = poll.Current;
            await ValidateRecordAsync(poll.Current, received);
            consumer.Acknowledge(poll.Current);
            if (restartEnumeration)
            {
                await poll.DisposeAsync();
                for (int index = 1; index < messageCount; index++)
                {
                    await using IAsyncEnumerator<ShareConsumeResult<int, ReadOnlyMemory<byte>>> next = consumer.PollAsync(timeout.Token).GetAsyncEnumerator();
                    await Assert.That(await next.MoveNextAsync()).IsTrue();
                    if (index == 1 && !useDefaultPollLimit)
                    {
                        await Assert.That(() => consumer.Acknowledge(firstRecord, AcknowledgeType.Renew))
                            .Throws<InvalidOperationException>();
                    }

                    await ValidateRecordAsync(next.Current, received);
                    consumer.Acknowledge(next.Current);
                }
            }
            else
            {
                for (int index = 1; index < messageCount; index++)
                {
                    await Assert.That(await poll.MoveNextAsync()).IsTrue();
                    if (index == 2 && !useDefaultPollLimit)
                    {
                        await Assert.That(() => consumer.Acknowledge(firstRecord, AcknowledgeType.Renew))
                            .Throws<InvalidOperationException>();
                    }

                    await ValidateRecordAsync(poll.Current, received);
                    consumer.Acknowledge(poll.Current);
                }
            }
        }

        await Assert.That(received.Count).IsEqualTo(messageCount);
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await consumer.CommitAsync(shutdown.Token);
        await consumer.CloseAsync(shutdown.Token);
    }

    private static async Task ValidateRecordAsync(ShareConsumeResult<int, ReadOnlyMemory<byte>> record, HashSet<int> received)
    {
        await Assert.That(received.Add(record.Key)).IsTrue();
        await Assert.That(record.DeliveryCount).IsEqualTo(1);
        await Assert.That(record.Value.Length).IsEqualTo(32);
        await Assert.That(BinaryPrimitives.ReadInt32LittleEndian(record.Value.Span)).IsEqualTo(record.Key);
        await Assert.That(record.Value.Span[sizeof(int)..].IndexOfAnyExcept((byte)record.Key)).IsEqualTo(-1);
        Header header = record.Headers.Single(static header => header.Key == "identity");
        await Assert.That(header.Value.Span.SequenceEqual(record.Value.Span)).IsTrue();
    }

    private sealed class ReadyBorrowedDeserializer : IDeserializer<ReadOnlyMemory<byte>>, IAsyncDeserializerPreparer<ReadOnlyMemory<byte>>
    {
        public ReadOnlyMemory<byte> Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return data;
        }
        public bool TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out ReadOnlyMemory<byte> value)
        {
            value = data;
            return true;
        }
        public ValueTask PrepareAsync(ReadOnlyMemory<byte> data, SerializationContext context, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("The borrowed deserializer is always prepared.");
        }
    }
}
