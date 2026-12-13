using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Integration;

[Category("ShareConsumer")]
[Category("ShareConsumerCore")]
[SupportsKafka(420)]
public class ShareConsumerBatchTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task FetchTruncatedLastBatch_DeliversEveryRecordThroughBatches()
    {
        // Each awaited 128 KB record is its own broker batch, so a 256 KB ShareFetch ends with a
        // batch cut at the byte limit. PollBatchesAsync must skip that tail and fetch it again.
        const int MessageCount = 12;
        const int PayloadSize = 128 * 1024;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"share-batch-truncated-{Guid.NewGuid():N}";
        await ConfigureEarliestAsync(group);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using (IKafkaProducer<int, byte[]> producer = await Kafka.CreateProducer<int, byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync(timeout.Token))
        {
            for (int index = 0; index < MessageCount; index++)
            {
                byte[] value = new byte[PayloadSize];
                value.AsSpan().Fill((byte)index);
                await producer.ProduceAsync(new ProducerMessage<int, byte[]>
                {
                    Topic = topic,
                    Partition = 0,
                    Key = index,
                    Value = value
                }, timeout.Token);
            }
        }

        await using IKafkaShareConsumer<int, ReadOnlyMemory<byte>> consumer = await Kafka.CreateShareConsumer<int, ReadOnlyMemory<byte>>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithValueDeserializer(Serializers.RawBytes)
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit)
            .WithFetchMaxBytes(256 * 1024).WithFetchMaxWaitMs(25)
            .BuildAsync(timeout.Token);
        consumer.Subscribe(topic);
        var received = new HashSet<int>();
        await foreach (ShareConsumeBatch<int, ReadOnlyMemory<byte>> batch in consumer.PollBatchesAsync(timeout.Token))
        {
            foreach (ShareBatchRecord<int, ReadOnlyMemory<byte>> record in batch)
            {
                await Assert.That(record.Value.Length).IsEqualTo(PayloadSize);
                await Assert.That(record.Value.Span[PayloadSize - 1]).IsEqualTo((byte)record.Key);
                received.Add(record.Key);
                batch.Acknowledge(record);
            }

            await consumer.CommitAsync(timeout.Token);
            if (received.Count == MessageCount)
            {
                break;
            }
        }

        await Assert.That(received.Count).IsEqualTo(MessageCount);
        await consumer.CloseAsync(timeout.Token);
    }

    [Test]
    public async Task LongHeaderRouting_ResumesColdPreparationAndPreservesBorrowedHeaders()
    {
        const int MessageCount = 16;
        string name = new string('r', 512);
        byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
        string unrelatedName = new string('u', 4096);
        byte[] unrelatedNameBytes = System.Text.Encoding.UTF8.GetBytes(unrelatedName);
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"share-batch-routing-{Guid.NewGuid():N}";
        await ConfigureEarliestAsync(group);
        await using IKafkaProducer<int, int> producer = await Kafka.CreateProducer<int, int>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLinger(TimeSpan.FromMinutes(1)).WithBatchSize(1024 * 1024).BuildAsync();
        for (int index = 0; index < MessageCount; index++)
        {
            await producer.FireAsync(new ProducerMessage<int, int>
            {
                Topic = topic,
                Partition = 0,
                Key = index,
                Value = index,
                Headers = new Headers
                {
                    { unrelatedName, "other"u8.ToArray() },
                    { name, "selected"u8.ToArray() }
                }
            });
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await producer.FlushAsync(timeout.Token);
        var preparer = new MidBatchPreparer();
        var router = new HeaderRoutingDeserializer<int>(name, new UnexpectedRouteDeserializer(),
            new HeaderDeserializerRoute<int>("selected"u8.ToArray(), preparer));
        await using IKafkaShareConsumer<int, int> consumer = await Kafka.CreateShareConsumer<int, int>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithValueDeserializer(router).WithAcknowledgementMode(ShareAcknowledgementMode.Explicit)
            .BuildAsync(timeout.Token);
        consumer.Subscribe(topic);
        int received = 0;
        await foreach (ShareConsumeBatch<int, int> batch in consumer.PollBatchesAsync(timeout.Token))
        {
            foreach (ShareBatchRecord<int, int> record in batch)
            {
                await Assert.That(record.Value).IsEqualTo(received++);
                int matched = 0;
                int unrelated = 0;
                foreach (ShareBatchHeader header in record.Headers)
                {
                    if (header.KeyUtf8.Span.SequenceEqual(nameBytes))
                    {
                        await Assert.That(header.Value.Span.SequenceEqual("selected"u8)).IsTrue();
                        matched++;
                    }

                    if (header.KeyUtf8.Span.SequenceEqual(unrelatedNameBytes))
                    {
                        await Assert.That(header.Value.Span.SequenceEqual("other"u8)).IsTrue();
                        unrelated++;
                    }
                }

                await Assert.That(matched).IsEqualTo(1);
                await Assert.That(unrelated).IsEqualTo(1);
                batch.Acknowledge(record);
            }

            await consumer.CommitAsync(timeout.Token);
            if (received == MessageCount)
            {
                break;
            }
        }

        await Assert.That(received).IsEqualTo(MessageCount);
        await Assert.That(preparer.Preparations).IsEqualTo(1);
        await consumer.CloseAsync(timeout.Token);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ColdPreparation_ResumesWithinProducerBatch(bool prepareKey)
    {
        const int MessageCount = 16;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"share-batch-preparation-{Guid.NewGuid():N}";
        await ConfigureEarliestAsync(group);
        await using IKafkaProducer<int, int> producer = await Kafka.CreateProducer<int, int>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLinger(TimeSpan.FromMinutes(1)).WithBatchSize(1024 * 1024).BuildAsync();
        for (int index = 0; index < MessageCount; index++)
        {
            await producer.FireAsync(new ProducerMessage<int, int>
            {
                Topic = topic,
                Partition = 0,
                Key = index,
                Value = index,
                Headers = Headers.Create("identity", new byte[] { (byte)index })
            });
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await producer.FlushAsync(timeout.Token);

        var preparer = new MidBatchPreparer();
        await using IKafkaShareConsumer<int, int> consumer = await Kafka.CreateShareConsumer<int, int>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithKeyDeserializer(prepareKey ? preparer : Serializers.Int32)
            .WithValueDeserializer(prepareKey ? Serializers.Int32 : preparer)
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit)
            .WithMaxPollRecords(MessageCount).BuildAsync(timeout.Token);
        consumer.Subscribe(topic);
        int received = 0;
        int largestBatch = 0;
        await foreach (ShareConsumeBatch<int, int> batch in consumer.PollBatchesAsync(timeout.Token))
        {
            largestBatch = Math.Max(largestBatch, batch.Count);
            foreach (ShareBatchRecord<int, int> record in batch)
            {
                await Assert.That(record.Key).IsEqualTo(received);
                await Assert.That(record.Value).IsEqualTo(received);
                int identityHeaders = 0;
                foreach (ShareBatchHeader header in record.Headers)
                {
                    // The producer may also propagate the test runner's trace context.
                    if (!header.KeyUtf8.Span.SequenceEqual("identity"u8))
                    {
                        continue;
                    }

                    await Assert.That(header.Value.Length).IsEqualTo(1);
                    await Assert.That(header.Value.Span[0]).IsEqualTo((byte)received);
                    identityHeaders++;
                }

                await Assert.That(identityHeaders).IsEqualTo(1);
                batch.Acknowledge(record);
                received++;
            }

            await consumer.CommitAsync(timeout.Token);
            if (received == MessageCount)
            {
                break;
            }
        }

        await Assert.That(received).IsEqualTo(MessageCount);
        await Assert.That(largestBatch).IsEqualTo(MessageCount);
        await Assert.That(preparer.Preparations).IsEqualTo(1);
        await consumer.CloseAsync(timeout.Token);
    }

    [Test]
    public async Task Unsubscribe_RedeliversUnparsedProducerBatchesBeforeLockExpiry()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"share-batch-unsubscribe-{Guid.NewGuid():N}";
        await ConfigureEarliestAsync(group);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        // Await each delivery to create distinct producer batches before fetching.
        await ShareConsumerTestHelper.ProduceAsync(producer, topic, count: 3);
        await using IKafkaShareConsumer<string, string> first = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit).BuildAsync();
        first.Subscribe(topic);
        using var initialTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<ShareConsumeBatch<string, string>> poll = first.PollBatchesAsync(initialTimeout.Token).GetAsyncEnumerator();
        await Assert.That(await poll.MoveNextAsync()).IsTrue();
        await Assert.That(poll.Current.Count).IsEqualTo(1);
        first.Unsubscribe();
        await Assert.That(await poll.MoveNextAsync()).IsFalse();

        // Keep the first consumer alive: Dispose/Close must not mask a missed release.
        // The broker's acquisition timeout is 30 seconds; release must happen sooner.
        using var releaseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using IKafkaShareConsumer<string, string> second = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync(releaseTimeout.Token);
        second.Subscribe(topic);
        var values = new HashSet<string?>();
        await foreach (ShareConsumeResult<string, string> record in second.PollAsync(releaseTimeout.Token))
        {
            values.Add(record.Value);
            second.Acknowledge(record);
            if (values.Count == 3)
            {
                break;
            }
        }

        string?[] expected = ["value-0", "value-1", "value-2"];
        await Assert.That(values).IsEquivalentTo(expected, StringComparer.Ordinal);
        await second.CommitAsync(releaseTimeout.Token);
    }

    [Test]
    [Arguments(false, AcknowledgeType.Accept, false)]
    [Arguments(false, AcknowledgeType.Reject, false)]
    [Arguments(true, AcknowledgeType.Accept, false)]
    [Arguments(true, AcknowledgeType.Reject, false)]
    [Arguments(false, AcknowledgeType.Reject, true)]
    public async Task Unsubscribe_SendsExplicitOutcomeAndReleasesRemainingRecords(bool batches, AcknowledgeType type, bool replaceSubscription)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"share-unsubscribe-explicit-{Guid.NewGuid():N}";
        await ConfigureEarliestAsync(group);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        await ShareConsumerTestHelper.ProduceAsync(producer, topic, count: 3);
        await using IKafkaShareConsumer<string, string> first = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit).BuildAsync();
        first.Subscribe(topic);
        using var initialTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string? acknowledgedValue;
        // Keep both enumerators alive until the end: disposing a poll must not mask the
        // outcome Unsubscribe sends.
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> recordPoll = first.PollAsync(initialTimeout.Token).GetAsyncEnumerator();
        await using IAsyncEnumerator<ShareConsumeBatch<string, string>> batchPoll = first.PollBatchesAsync(initialTimeout.Token).GetAsyncEnumerator();
        if (batches)
        {
            await Assert.That(await batchPoll.MoveNextAsync()).IsTrue();
            ShareConsumeBatch<string, string> batch = batchPoll.Current;
            await Assert.That(batch.Count).IsEqualTo(1);
            acknowledgedValue = null;
            foreach (ShareBatchRecord<string, string> record in batch)
            {
                acknowledgedValue = record.Value;
                batch.Acknowledge(record, type);
            }
        }
        else
        {
            await Assert.That(await recordPoll.MoveNextAsync()).IsTrue();
            acknowledgedValue = recordPoll.Current.Value;
            if (replaceSubscription)
            {
                first.Subscribe(await KafkaContainer.CreateTestTopicAsync(partitions: 1));
            }

            first.Acknowledge(recordPoll.Current, type);
        }

        // No commit: Unsubscribe itself must send the recorded outcome, and release the
        // records the application never acknowledged.
        first.Unsubscribe();

        // The broker's acquisition timeout is 30 seconds; release must happen sooner.
        using var releaseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using IKafkaShareConsumer<string, string> second = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync(releaseTimeout.Token);
        second.Subscribe(topic);
        var values = new List<string?>();
        await foreach (ShareConsumeResult<string, string> record in second.PollAsync(releaseTimeout.Token))
        {
            values.Add(record.Value);
            second.Acknowledge(record);
            if (values.Count == 2)
            {
                break;
            }
        }
        // One partition redelivers in offset order, so a released first record would come first.
        string?[] produced = ["value-0", "value-1", "value-2"];
        await Assert.That(values).IsEquivalentTo(produced.Where(value => value != acknowledgedValue), StringComparer.Ordinal);
        await second.CommitAsync(releaseTimeout.Token);
    }

    [Test]
    [Arguments(1)]
    [Arguments(4)]
    public async Task NativeResponsePayload_RemainsReadableThroughBatchDelivery(int messageCount)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"share-batch-native-{Guid.NewGuid():N}";
        await ConfigureEarliestAsync(group);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        string[] values = new string[messageCount];
        for (int index = 0; index < messageCount; index++)
        {
            values[index] = new string((char)('a' + index), 128 * 1024);
            await producer.ProduceAsync(new Dekaf.Producer.ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = 0,
                Key = index.ToString(),
                Value = values[index]
            });
        }

        await producer.FlushAsync();
        await using IKafkaShareConsumer<string, string> consumer = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit).WithMaxPollRecords(messageCount)
            .BuildAsync();
        consumer.Subscribe(topic);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var received = new HashSet<int>();
        await foreach (ShareConsumeBatch<string, string> batch in consumer.PollBatchesAsync(timeout.Token))
        {
            foreach (ShareBatchRecord<string, string> record in batch)
            {
                int index = int.Parse(record.Key!);
                await Assert.That(received.Add(index)).IsTrue();
                await Assert.That(record.Value).IsEqualTo(values[index]);
                batch.Acknowledge(record);
            }

            await consumer.CommitAsync(timeout.Token);
            if (received.Count == messageCount)
            {
                break;
            }
        }

        await Assert.That(received.Count).IsEqualTo(messageCount);
        await consumer.CloseAsync(timeout.Token);
    }

    [Test]
    [Arguments(ShareAcknowledgementMode.Implicit)]
    [Arguments(ShareAcknowledgementMode.Explicit)]
    public async Task UnreadBatch_DisposingPollReleasesLocalTracking(ShareAcknowledgementMode mode)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"share-batch-unread-{Guid.NewGuid():N}";
        await ConfigureEarliestAsync(group);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        await ShareConsumerTestHelper.ProduceAsync(producer, topic, count: 3);
        await using IKafkaShareConsumer<string, string> consumer = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithAcknowledgementMode(mode).BuildAsync();
        consumer.Subscribe(topic);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ShareBatchAcknowledgements<string, string>? tracker = null;
        await foreach (ShareConsumeBatch<string, string> batch in consumer.PollBatchesAsync(timeout.Token))
        {
            await Assert.That(batch.Count).IsGreaterThan(0);
            tracker = batch.Storage.Tracker;
            break;
        }

        await Assert.That(tracker).IsNotNull();
        await Assert.That(tracker!.HasPending).IsFalse();
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
        await consumer.CommitAsync(timeout.Token);
        await Assert.That(tracker.RetainedBatchCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(32)]
    [Arguments(131072)]
    [SupportsKafka(430)]
    public async Task RenewedBatch_ReplaysBorrowedPayloadThroughNewLease(int payloadBytes)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"share-batch-renew-{Guid.NewGuid():N}";
        await ConfigureEarliestAsync(group);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        string payload = new string('x', payloadBytes);
        await producer.ProduceAsync(new Dekaf.Producer.ProducerMessage<string, string>
        {
            Topic = topic,
            Partition = 0,
            Key = "key-0",
            Value = payload,
            Headers = new Dekaf.Serialization.Headers { { "batch-identity", "retained"u8.ToArray() } }
        });
        await producer.FlushAsync();
        await using IKafkaShareConsumer<string, string> consumer = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit).WithMaxPollRecords(1).BuildAsync();
        consumer.Subscribe(topic);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<ShareConsumeBatch<string, string>> poll = consumer.PollBatchesAsync(timeout.Token).GetAsyncEnumerator();
        await Assert.That(await poll.MoveNextAsync()).IsTrue();
        ShareConsumeBatch<string, string> first = poll.Current;
        ShareConsumeBatch<string, string>.Enumerator records = first.GetEnumerator();
        await Assert.That(records.MoveNext()).IsTrue();
        ShareBatchRecord<string, string> original = records.Current;
        long offset = original.Offset;
        string value = original.Value;
        int deliveryCount = original.DeliveryCount;
        first.Acknowledge(original, AcknowledgeType.Renew);
        await consumer.CommitAsync(timeout.Token);
        await Assert.That(consumer.AcquisitionLockTimeoutMs).IsNotNull();
        await Assert.That(await poll.MoveNextAsync()).IsTrue();
        await Assert.That(() => original.Value).Throws<ObjectDisposedException>();
        ShareConsumeBatch<string, string> renewed = poll.Current;
        ShareConsumeBatch<string, string>.Enumerator replays = renewed.GetEnumerator();
        await Assert.That(replays.MoveNext()).IsTrue();
        await Assert.That(replays.Current.Offset).IsEqualTo(offset);
        await Assert.That(replays.Current.Value).IsEqualTo(value);
        await Assert.That(replays.Current.KeyBytes.Span.SequenceEqual("key-0"u8)).IsTrue();
        await Assert.That(replays.Current.ValueBytes.Span.SequenceEqual(System.Text.Encoding.UTF8.GetBytes(payload))).IsTrue();
        bool foundHeader = false;
        foreach (ShareBatchHeader header in replays.Current.Headers)
        {
            if (!header.KeyUtf8.Span.SequenceEqual("batch-identity"u8))
            {
                continue;
            }

            foundHeader = true;
            await Assert.That(header.Value.Span.SequenceEqual("retained"u8)).IsTrue();
        }

        await Assert.That(foundHeader).IsTrue();
        await Assert.That(replays.Current.DeliveryCount).IsEqualTo(deliveryCount);
        renewed.Acknowledge(replays.Current);
        await consumer.CommitAsync(timeout.Token);
    }

    [Test]
    [Arguments(false, AcknowledgeType.Accept)]
    [Arguments(true, AcknowledgeType.Accept)]
    [Arguments(true, AcknowledgeType.Release)]
    [Arguments(true, AcknowledgeType.Reject)]
    public async Task PartialBatch_ClosePreservesDispositionAndRedeliversRemainingRecords(
        bool explicitAcknowledgement, AcknowledgeType type)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"share-batch-{Guid.NewGuid():N}";
        await ConfigureEarliestAsync(group);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        await ShareConsumerTestHelper.ProduceAsync(producer, topic, count: 3);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        string? firstValue = null;
        ShareBatchRecord<string, string> firstRecord = default;
        await using (IKafkaShareConsumer<string, string> first = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithAcknowledgementMode(explicitAcknowledgement
                ? ShareAcknowledgementMode.Explicit : ShareAcknowledgementMode.Implicit)
            .BuildAsync())
        {
            first.Subscribe(topic);
            await foreach (ShareConsumeBatch<string, string> batch in first.PollBatchesAsync(timeout.Token))
            {
                foreach (ShareBatchRecord<string, string> record in batch)
                {
                    firstRecord = record;
                    firstValue = record.Value;
                    await Assert.That(record.DeliveryCount).IsGreaterThanOrEqualTo(1);
                    if (explicitAcknowledgement)
                    {
                        batch.Acknowledge(record, type);
                    }

                    break;
                }

                break;
            }
        }

        await Assert.That(firstValue).IsNotNull();
        await Assert.That(() => firstRecord.Value).Throws<ObjectDisposedException>();
        await using IKafkaShareConsumer<string, string> second = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group).BuildAsync();
        second.Subscribe(topic);
        bool terminal = explicitAcknowledgement && type is AcknowledgeType.Accept or AcknowledgeType.Reject;
        int expectedCount = terminal ? 2 : 3;
        var values = new List<string?>();
        await foreach (ShareConsumeResult<string, string> record in second.PollAsync(timeout.Token))
        {
            values.Add(record.Value);
            second.Acknowledge(record);
            if (values.Count == expectedCount)
            {
                break;
            }
        }

        string?[] producedValues = ["value-0", "value-1", "value-2"];
        IEnumerable<string?> expected = terminal ? producedValues.Where(value => value != firstValue) : producedValues;
        await Assert.That(values).IsEquivalentTo(expected, StringComparer.Ordinal);
        await second.CommitAsync(timeout.Token);
    }

    [Test]
    public async Task UnreadableRecord_IsRejected_AndTheRestOfTheFetchIsDelivered()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"share-batch-unreadable-{Guid.NewGuid():N}";
        await ConfigureEarliestAsync(group);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        string[] values = ["1", "not a number", "3", "4"];
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLinger(TimeSpan.FromMinutes(1)).BuildAsync(timeout.Token))
        {
            // One producer batch holds the unreadable record and the readable ones around it.
            foreach (string value in values)
            {
                await producer.FireAsync(new ProducerMessage<string, string> { Topic = topic, Partition = 0, Key = "key", Value = value });
            }

            await producer.FlushAsync(timeout.Token);
        }

        var received = new List<(int Value, int DeliveryCount)>();
        var failures = new List<RecordDeserializationException>();
        await using (IKafkaShareConsumer<string, int> consumer = await Kafka.CreateShareConsumer<string, int>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithValueDeserializer(new NumberTextDeserializer())
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit)
            .BuildAsync(timeout.Token))
        {
            consumer.Subscribe(topic);
            while (received.Count < 3)
            {
                try
                {
                    await foreach (ShareConsumeBatch<string, int> batch in consumer.PollBatchesAsync(timeout.Token))
                    {
                        foreach (ShareBatchRecord<string, int> record in batch)
                        {
                            received.Add((record.Value, record.DeliveryCount));
                            batch.Acknowledge(record);
                        }

                        if (received.Count >= 3)
                        {
                            break;
                        }
                    }
                }
                catch (RecordDeserializationException exception)
                {
                    failures.Add(exception);
                    consumer.Acknowledge(exception, AcknowledgeType.Reject);
                }
            }

            await consumer.CommitAsync(timeout.Token);
        }

        // A delivery count of 1 shows that no record waited for its acquisition lock to expire.
        await Assert.That(received).IsEquivalentTo([(1, 1), (3, 1), (4, 1)], EqualityComparer<(int, int)>.Default);
        await Assert.That(failures.Count).IsEqualTo(1);
        await Assert.That(failures[0].TopicPartition).IsEqualTo(new TopicPartition(topic, 0));
        await Assert.That(failures[0].Offset).IsEqualTo(1L);
        await Assert.That(System.Text.Encoding.UTF8.GetString(failures[0].ValueData!)).IsEqualTo("not a number");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StoppingBetweenBatches_KeepsTheUnreadBatchesForTheNextPoll(bool cancel)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"share-batch-unread-{Guid.NewGuid():N}";
        await ConfigureEarliestAsync(group);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync(timeout.Token))
        {
            // Awaiting each record puts it in its own producer batch.
            for (int value = 0; value < 3; value++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string> { Topic = topic, Partition = 0, Key = "key", Value = $"{value}" }, timeout.Token);
            }
        }

        var received = new List<(string Value, int DeliveryCount)>();
        await using (IKafkaShareConsumer<string, string> consumer = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit)
            .BuildAsync(timeout.Token))
        {
            consumer.Subscribe(topic);
            while (received.Count < 3)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                try
                {
                    await foreach (ShareConsumeBatch<string, string> batch in consumer.PollBatchesAsync(stop.Token))
                    {
                        foreach (ShareBatchRecord<string, string> record in batch)
                        {
                            received.Add((record.Value, record.DeliveryCount));
                            batch.Acknowledge(record);
                        }

                        if (!cancel)
                        {
                            break;
                        }

                        await stop.CancelAsync();
                    }
                }
                catch (OperationCanceledException) when (!timeout.IsCancellationRequested)
                {
                    // Expected: the next iteration polls with a new token.
                }
            }

            await consumer.CommitAsync(timeout.Token);
        }

        // A delivery count of 1 shows that no record waited for its acquisition lock to expire.
        await Assert.That(received).IsEquivalentTo([("0", 1), ("1", 1), ("2", 1)], EqualityComparer<(string, int)>.Default);
    }

    private sealed class NumberTextDeserializer : IDeserializer<int>
    {
        public int Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return int.Parse(System.Text.Encoding.UTF8.GetString(data.Span), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private sealed class UnexpectedRouteDeserializer : IDeserializer<int>
    {
        public int Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            throw new InvalidOperationException("The configured header route was not selected.");
        }
    }

    private sealed class MidBatchPreparer : IDeserializer<int>, IAsyncDeserializerPreparer<int>
    {
        internal int Preparations;

        public int Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            throw new InvalidOperationException("Use the preparation-aware path.");
        }

        public bool TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out int value)
        {
            value = Serializers.Int32.Deserialize(data, context);
            return value != 3 || Preparations != 0;
        }

        public async ValueTask PrepareAsync(ReadOnlyMemory<byte> data, SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            Preparations++;
        }
    }

    private async Task ConfigureEarliestAsync(string group)
    {
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [new ConfigResource { Type = ConfigResourceType.Group, Name = group }] =
                [ConfigAlter.Set("share.auto.offset.reset", "earliest")]
        });
    }
}
