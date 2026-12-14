using System.Diagnostics;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Tests.Integration;

[Category("Producer")]
public sealed class ProducerLimitBoundaryTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private const int BoundarySize = 1_024;
    private const int TraceparentValueLength = 55;
    private static readonly Header[] s_injectedTraceHeaders =
        [new("traceparent", new byte[TraceparentValueLength])];

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BufferMemory_OversizedRecordFailsLocally_ProducerStillDelivers(bool fireAndForget)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        await using IKafkaProducer<byte[], byte[]> producer = await Kafka.CreateProducer<byte[], byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("buffer-memory-boundary-producer")
            .WithBufferMemory(4096)
            .WithBatchSize(16_384)
            .WithMaxRequestSize(32_768)
            .WithMaxBlock(TimeSpan.FromSeconds(30))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // The timeout is only a deadlock guard: the expected failure is MessageTooLarge,
        // never cancellation or MaxBlockMs. Both records fit BatchSize and MaxRequestSize.
        ProduceException? exception = await Assert.That(async () =>
        {
            if (fireAndForget)
            {
                var delivery = new TaskCompletionSource<RecordMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
                await producer.FireAsync(new ProducerMessage<byte[], byte[]>
                {
                    Topic = topic,
                    Value = new byte[4096]
                }, (metadata, error) =>
                {
                    if (error is not null)
                    {
                        delivery.TrySetException(error);
                    }
                    else
                    {
                        delivery.TrySetResult(metadata);
                    }
                }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                await delivery.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            else
            {
                await producer.ProduceAsync(topic, null, new byte[4096]).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }).Throws<ProduceException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(exception.IsRetriable).IsFalse();
        await Assert.That(exception.Topic).IsEqualTo(topic);
        await Assert.That(exception.Partition).IsEqualTo(0);
        await Assert.That(exception.Message).Contains("BufferMemory");

        byte[] firstValue = new byte[] { 0x12 };
        byte[] secondValue = new byte[] { 0x34 };
        RecordMetadata first = await producer.ProduceAsync(topic, null, firstValue);
        RecordMetadata second = await producer.ProduceAsync(topic, null, secondValue);
        await Assert.That(first.Offset).IsEqualTo(0);
        await Assert.That(second.Offset).IsEqualTo(1);
        await AssertOnlyExpectedRecords(topic, firstValue, secondValue);
    }

    [Test]
    public async Task MaxRequestSize_ExactRequestSucceeds_OneByteOverIsRejectedLocallyWithoutDrop()
    {
        using ActivityListener activityListener = ListenToDekafActivities();
        string topic = await KafkaContainer.CreateTestTopicAsync();
        int maxEncodedBatchSize = ProduceRequestSizeCalculator.GetMaxEncodedBatchSize(
            BoundarySize,
            transactionalId: null,
            topic);
        byte[] exactPayload = CreatePayloadForEncodedBatchSize(maxEncodedBatchSize);
        byte[] oversizedPayload = new byte[exactPayload.Length + 1];
        oversizedPayload.AsSpan().Fill(0x2A);
        byte[] sentinel = new byte[] { 0x7F };

        await Assert.That(ProduceRequestSizeCalculator.GetConservativeSingleBatchRequestBodySize(
            transactionalId: null,
            topic,
            GetEncodedBatchSize(exactPayload.Length))).IsEqualTo(BoundarySize);
        await Assert.That(ProduceRequestSizeCalculator.GetConservativeSingleBatchRequestBodySize(
            transactionalId: null,
            topic,
            GetEncodedBatchSize(oversizedPayload.Length))).IsEqualTo(BoundarySize + 1);

        await using IKafkaProducer<byte[], byte[]> producer = await Kafka.CreateProducer<byte[], byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("request-boundary-producer")
            .WithAcks(Acks.All)
            .WithBatchSize(BoundarySize * 2)
            .WithMaxRequestSize(BoundarySize)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata exactResult = await producer.ProduceAsync(topic, null, exactPayload);

        ProduceException? exception = await Assert.That(async () =>
        {
            await producer.ProduceAsync(topic, null, oversizedPayload);
        }).Throws<ProduceException>();

        RecordMetadata sentinelResult = await producer.ProduceAsync(topic, null, sentinel);

        await Assert.That(exactResult.Offset).IsEqualTo(0);
        await Assert.That(sentinelResult.Offset).IsEqualTo(1);
        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(exception.Topic).IsEqualTo(topic);
        await Assert.That(exception.Partition).IsEqualTo(0);

        await AssertOnlyExpectedRecords(topic, exactPayload, sentinel);
    }

    [Test]
    public async Task BrokerMessageMaxBytes_ExactBatchSucceeds_OneByteOverIsRejectedWithoutDrop()
    {
        using ActivityListener activityListener = ListenToDekafActivities();
        string topic = $"broker-size-boundary-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        await admin.CreateTopicsAsync([
            new NewTopic
            {
                Name = topic,
                NumPartitions = 1,
                ReplicationFactor = 1,
                Configs = new Dictionary<string, string>
                {
                    ["max.message.bytes"] = BoundarySize.ToString()
                }
            }
        ]);

        byte[] exactPayload = CreatePayloadForEncodedBatchSize(BoundarySize);
        byte[] oversizedPayload = new byte[exactPayload.Length + 1];
        oversizedPayload.AsSpan().Fill(0x3B);
        byte[] sentinel = new byte[] { 0x6E };

        await using IKafkaProducer<byte[], byte[]> producer = await Kafka.CreateProducer<byte[], byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("broker-boundary-producer")
            .WithAcks(Acks.All)
            .WithBatchSize(BoundarySize * 4)
            .WithMaxRequestSize(BoundarySize * 4)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata exactResult = await producer.ProduceAsync(topic, null, exactPayload);

        ProduceException? exception = await Assert.That(async () =>
        {
            await producer.ProduceAsync(topic, null, oversizedPayload);
        }).Throws<ProduceException>();

        RecordMetadata sentinelResult = await producer.ProduceAsync(topic, null, sentinel);

        await Assert.That(exactResult.Offset).IsEqualTo(0);
        await Assert.That(sentinelResult.Offset).IsEqualTo(1);
        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(exception.Topic).IsEqualTo(topic);
        await Assert.That(exception.Partition).IsEqualTo(0);

        await AssertOnlyExpectedRecords(topic, exactPayload, sentinel);
    }

    [Test]
    public async Task MaxRequestSize_RaisedAboveDefault_DeliversRecordLargerThanBatchSize()
    {
        const int PayloadSize = 3 * 1024 * 1024;
        string topic = $"large-record-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        await admin.CreateTopicsAsync([
            new NewTopic
            {
                Name = topic,
                NumPartitions = 1,
                ReplicationFactor = 1,
                Configs = new Dictionary<string, string>
                {
                    ["max.message.bytes"] = (PayloadSize * 2).ToString(),

                    // The test broker uses 1 MiB segments, and a batch cannot be larger than a segment.
                    ["segment.bytes"] = (PayloadSize * 4).ToString()
                }
            }
        ]);

        byte[] largePayload = new byte[PayloadSize];
        largePayload.AsSpan().Fill(0x3B);
        byte[] sentinel = [0x6E];

        // The batch size stays at its 1 MiB default: only the request limit has to be raised.
        await using IKafkaProducer<byte[], byte[]> producer = await Kafka.CreateProducer<byte[], byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("large-record-producer")
            .WithMaxRequestSize(PayloadSize * 2)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata largeResult = await producer.ProduceAsync(topic, null, largePayload);
        RecordMetadata sentinelResult = await producer.ProduceAsync(topic, null, sentinel);

        await Assert.That(largeResult.Offset).IsEqualTo(0);
        await Assert.That(sentinelResult.Offset).IsEqualTo(1);

        await using IKafkaConsumer<byte[], byte[]> consumer = await Kafka.CreateConsumer<byte[], byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"large-record-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        ConsumeResult<byte[], byte[]>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));

        await Assert.That(consumed).IsNotNull();
        await Assert.That(consumed!.Value.Value.AsSpan().SequenceEqual(largePayload)).IsTrue();
    }

    private async Task AssertOnlyExpectedRecords(string topic, byte[] firstValue, byte[] secondValue)
    {
        await using IKafkaConsumer<byte[], byte[]> consumer = await Kafka.CreateConsumer<byte[], byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"boundary-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        ConsumeResult<byte[], byte[]>? first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));
        ConsumeResult<byte[], byte[]>? second = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));
        ConsumeResult<byte[], byte[]>? unexpected = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));

        await Assert.That(first).IsNotNull();
        await Assert.That(first!.Value.Value).IsEquivalentTo(firstValue, EqualityComparer<byte>.Default);
        await Assert.That(second).IsNotNull();
        await Assert.That(second!.Value.Value).IsEquivalentTo(secondValue, EqualityComparer<byte>.Default);
        await Assert.That(unexpected).IsNull();
    }

    private static byte[] CreatePayloadForEncodedBatchSize(int targetSize)
    {
        for (int payloadLength = 0; payloadLength < targetSize; payloadLength++)
        {
            int encodedSize = GetEncodedBatchSize(payloadLength);
            if (encodedSize == targetSize)
            {
                return new byte[payloadLength];
            }

            if (encodedSize > targetSize)
            {
                break;
            }
        }

        throw new InvalidOperationException($"No single-record payload encodes to exactly {targetSize} bytes.");
    }

    private static int GetEncodedBatchSize(int payloadLength)
    {
        int bodySize = Record.ComputeBodySize(
            timestampDelta: 0,
            offsetDelta: 0,
            isKeyNull: true,
            keyLength: 0,
            isValueNull: false,
            valueLength: payloadLength,
            headers: s_injectedTraceHeaders,
            headerCount: s_injectedTraceHeaders.Length);
        return RecordBatch.TotalBatchHeaderSize + Record.VarIntSize(bodySize) + bodySize;
    }

    private static ActivityListener ListenToDekafActivities()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }
}
