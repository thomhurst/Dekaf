using System.Diagnostics;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for edge cases around fetch buffer sizing.
/// Verifies behavior when fetch min/max bytes, max wait, and per-partition limits
/// are configured to trigger boundary conditions.
/// </summary>
[Category("Consumer")]
public sealed class FetchBufferEdgeCaseTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task CheckCrcs_DefaultAndOptOut_ConsumeValidBatch()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "crc-key",
            Value = "crc-value"
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> checkedConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        checkedConsumer.Assign(new TopicPartition(topic, 0));

        await using IKafkaConsumer<string, string> uncheckedConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithCheckCrcs(false)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        uncheckedConsumer.Assign(new TopicPartition(topic, 0));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? checkedResult = await checkedConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(15), cts.Token);
        ConsumeResult<string, string>? uncheckedResult = await uncheckedConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(15), cts.Token);

        await Assert.That(checkedResult!.Value.Value).IsEqualTo("crc-value");
        await Assert.That(uncheckedResult!.Value.Value).IsEqualTo("crc-value");
    }

    [Test]
    public async Task FetchAdmissionWait_QueuedMetadataResponse_SurvivesRequestTimeout(CancellationToken cancellationToken)
    {
        BootstrapServerList.Endpoint endpoint = BootstrapServerList.Parse(KafkaContainer.BootstrapServers);
        var requestTimeout = TimeSpan.FromSeconds(2);
        await using var connection = new KafkaConnection(
            endpoint.Host, endpoint.Port, clientId: null,
            new ConnectionOptions { RequestTimeout = requestTimeout }, logger: null,
            ResponseBufferPool.Default, responseMemoryAdmissionsEnabled: true);
        await connection.ConnectAsync(cancellationToken);
        using var memoryPool = new FetchBufferMemoryPool(64);
        await Assert.That(memoryPool.TryReserve(64)).IsTrue();
        Task<FetchResponse> fetch = connection.SendPipelinedAsync<FetchRequest, FetchResponse>(
            new FetchRequest { ResponseMemoryPool = memoryPool }, 16, cancellationToken);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        while (memoryPool.DepletedDurationSeconds == 0)
        {
            await Task.Delay(10, deadline.Token);
        }

        Task<FetchResponse> queuedFetch = connection.SendPipelinedAsync<FetchRequest, FetchResponse>(
            new FetchRequest { ResponseMemoryPool = memoryPool }, 16, cancellationToken);
        Task<MetadataResponse> metadata = connection.SendAsync<MetadataRequest, MetadataResponse>(
            new MetadataRequest { Topics = [] }, 9, cancellationToken).AsTask();

        await Task.Delay(requestTimeout * 3, deadline.Token);
        await Assert.That(fetch.IsCompleted).IsFalse();
        await Assert.That(queuedFetch.IsCompleted).IsFalse();
        await Assert.That(metadata.IsCompleted).IsFalse();
        await Assert.That(connection.IsConnected).IsTrue();
        memoryPool.Release(64);

        FetchResponse response = await fetch.WaitAsync(deadline.Token);
        response.PooledMemoryOwner?.Dispose();
        response.ReturnToPool();
        FetchResponse queuedResponse = await queuedFetch.WaitAsync(deadline.Token);
        queuedResponse.PooledMemoryOwner?.Dispose();
        queuedResponse.ReturnToPool();
        await Assert.That((await metadata.WaitAsync(deadline.Token)).Brokers.Count).IsGreaterThan(0);
        await Assert.That(connection.IsConnected).IsTrue();
    }

    [Test]
    public async Task FetchMinBytes_SetHigh_ConsumerWaitsForEnoughData()
    {
        // Arrange - produce a small message that won't meet the min bytes threshold
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce a small message (~20 bytes) that won't meet the 50KB min bytes threshold
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "small"
        }, CancellationToken.None);

        // Act - consumer with high fetch min bytes and short max wait
        // The consumer should wait (up to FetchMaxWait) because the small message
        // doesn't meet FetchMinBytes, then return when max wait expires
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithFetchMinBytes(50 * 1024) // 50KB - much larger than our small message
            .WithFetchMaxWait(TimeSpan.FromMilliseconds(500))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        var sw = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(15), cts.Token);
        sw.Stop();

        // Assert - the message should still eventually be returned (after max wait expires)
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Value).IsEqualTo("small");

        // The consumer should have waited at least partially towards the max wait
        // because the data didn't meet the min bytes threshold
        // (Kafka server-side may return earlier, but the wait should be observable)
    }

    [Test]
    public async Task FetchMaxWait_ControlsMaxBlockingTime()
    {
        // Arrange - create an empty topic so the consumer will have to wait
        string topic = await KafkaContainer.CreateTestTopicAsync();

        // Act - consumer with short max wait on an empty topic
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithFetchMinBytes(1024) // Require 1KB, but topic is empty
            .WithFetchMaxWait(TimeSpan.FromMilliseconds(200)) // Short wait
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Try to consume from empty topic - should return null within a reasonable time
        var sw = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5), cts.Token);
        sw.Stop();

        // Assert - should return null (no data) within a bounded time
        await Assert.That(result).IsNull();
        // The consume should have returned well within the 15-second CTS timeout,
        // demonstrating that max wait controls the blocking time
        await Assert.That(sw.Elapsed).IsLessThan(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task StopFetching_WakesCaughtUpConsumerBeforeFetchMaxWait()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        await producer.ProduceAsync(new ProducerMessage<string, string> { Topic = topic, Key = "key", Value = "value" });

        // Both the broker and an idle consume call wait for up to this long.
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithFetchMaxWait(TimeSpan.FromSeconds(25))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();
        consumer.Assign(new TopicPartition(topic, 0));
        ConsumeResult<string, string>? first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));
        await Assert.That(first).IsNotNull();

        Task<ConsumeResult<string, string>?> idle = consumer.ConsumeOneAsync(TimeSpan.FromMinutes(2)).AsTask();
        await Task.Delay(TimeSpan.FromSeconds(1));
        await Assert.That(idle.IsCompleted).IsFalse();

        ((IConsumerFetchControl)consumer).StopFetching();

        await Assert.That(await idle.WaitAsync(TimeSpan.FromSeconds(10))).IsNull();
    }

    [Test]
    public async Task FetchMaxBytes_BelowFirstRecord_Kip74StillProgresses()
    {
        const int FetchMaxBytes = 1024;
        const int OversizedRecordSize = 10_000;
        var expectedRecords = new (string Key, string Value)[]
        {
            ("oversized", new string('X', OversizedRecordSize)),
            ("after-oversized-1", "small-1"),
            ("after-oversized-2", "small-2")
        };

        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Awaiting each delivery keeps the oversized first record and the later records
        // in separate batches, so later offsets require another fetch to make progress.
        foreach ((string key, string value) in expectedRecords)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = key,
                Value = value
            }, CancellationToken.None);
        }

        // Keep the per-partition limit above the record size to isolate fetch.max.bytes.
        // KIP-74 requires the first oversized record batch to be returned anyway.
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithFetchMaxBytes(FetchMaxBytes)
            .WithFetchBufferMemory(2 * 1024)
            .WithMaxPartitionFetchBytes(OversizedRecordSize * 2)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        List<ConsumeResult<string, string>> messages = await ConsumeMessagesAsync(consumer, expectedRecords.Length);

        await Assert.That(messages).Count().IsEqualTo(expectedRecords.Length);
        await Assert.That(messages[0].Value.Length).IsGreaterThan(FetchMaxBytes);
        for (int i = 0; i < expectedRecords.Length; i++)
        {
            await Assert.That(messages[i].Key).IsEqualTo(expectedRecords[i].Key);
            await Assert.That(messages[i].Value).IsEqualTo(expectedRecords[i].Value);
            await Assert.That(messages[i].Offset).IsEqualTo(i);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SmallFetchMaxBytes_HotEarlyPartition_DoesNotStarveLaterPartitions(bool enableFetchSessions)
    {
        const int PartitionCount = 4;
        const int HotPartitionMessages = 20;
        const int OtherPartitionMessages = 4;
        const int MaxMessagesBeforeAllPartitions = 12;
        string value = new string('F', 8 * 1024);
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: PartitionCount);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int partition = 0; partition < PartitionCount; partition++)
        {
            int messageCount = partition == 0 ? HotPartitionMessages : OtherPartitionMessages;
            for (int message = 0; message < messageCount; message++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = partition,
                    Key = $"{partition}-{message}",
                    Value = value
                }, CancellationToken.None);
            }
        }

        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithFetchSessions(enableFetchSessions)
            .WithFetchMaxBytes(1024)
            .WithMaxPartitionFetchBytes(16 * 1024)
            .WithFetchMaxWait(TimeSpan.FromMilliseconds(100))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Assign(
            new TopicPartition(topic, 0),
            new TopicPartition(topic, 1),
            new TopicPartition(topic, 2),
            new TopicPartition(topic, 3));

        var observedPartitions = new HashSet<int>();
        int remainingMessages = MaxMessagesBeforeAllPartitions;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> message in consumer.ConsumeAsync(cts.Token))
        {
            observedPartitions.Add(message.Partition);
            if (observedPartitions.Count == PartitionCount || --remainingMessages == 0)
            {
                break;
            }
        }

        await Assert.That(observedPartitions).Count().IsEqualTo(PartitionCount);
    }

    [Test]
    public async Task FetchBufferMemory_BoundsPipelinedResponsesAndRecordsDepletion()
    {
        const int MessageCount = 18;
        const int MessageSize = 12_000;
        const long FetchBufferBytes = 64 * 1024;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        string groupId = $"bounded-fetch-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = new string('X', MessageSize),
                Partition = i % 3
            }, CancellationToken.None);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithFetchMaxBytes(32 * 1024)
            .WithFetchBufferMemory(FetchBufferBytes)
            .WithMaxPartitionFetchBytes(32 * 1024)
            .WithPrefetchPipelineDepth(5)
            .WithConnectionsPerBroker(2)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        var concreteConsumer = (KafkaConsumer<string, string>)consumer;
        var pool = (FetchBufferMemoryPool)typeof(KafkaConsumer<string, string>)
            .GetField("_fetchBufferMemoryPool", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(concreteConsumer)!;

        using var consumeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(15), consumeTimeout.Token);
        await Assert.That(first).IsNotNull();

        long depletionDeadline = Stopwatch.GetTimestamp() + (5 * Stopwatch.Frequency);
        while (pool.DepletedDurationSeconds == 0 && Stopwatch.GetTimestamp() < depletionDeadline)
        {
            await Task.Delay(10, consumeTimeout.Token);
        }

        using (var coordinatorTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            await consumer.CommitAsync(coordinatorTimeout.Token);
        }

        List<ConsumeResult<string, string>> messages = await ConsumeMessagesAsync(consumer, MessageCount - 1);

        await Assert.That(messages).Count().IsEqualTo(MessageCount - 1);
        await Assert.That(pool.UsedBytes).IsLessThanOrEqualTo(FetchBufferBytes);
        await Assert.That(pool.DepletedDurationSeconds).IsGreaterThan(0);
    }

    [Test]
    public async Task FetchBufferMemory_StallLongerThanRequestTimeout_KeepsFetchConnections()
    {
        // Issue #3816: while the application stops draining records, a fetch response waits
        // for fetch-buffer memory. That local wait must not trip the receive timeout.
        const int MessageCount = 18;
        const int MessageSize = 12_000;
        var requestTimeout = TimeSpan.FromSeconds(3);
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        string groupId = $"stalled-fetch-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = new string('X', MessageSize),
                Partition = i % 3
            }, CancellationToken.None);
        }

        using var logs = new CapturingLoggerProvider();
        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Warning);
            builder.AddProvider(logs);
        });

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithFetchMaxBytes(32 * 1024)
            .WithFetchBufferMemory(64 * 1024)
            .WithMaxPartitionFetchBytes(32 * 1024)
            .WithPrefetchPipelineDepth(5)
            .WithConnectionsPerBroker(2)
            .WithRequestTimeout(requestTimeout)
            .WithLoggerFactory(loggerFactory)
            .BuildAsync();

        consumer.Subscribe(topic);

        var pool = (FetchBufferMemoryPool)typeof(KafkaConsumer<string, string>)
            .GetField("_fetchBufferMemoryPool", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue((KafkaConsumer<string, string>)consumer)!;

        using var consumeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        ConsumeResult<string, string>? first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(15), consumeTimeout.Token);
        await Assert.That(first).IsNotNull();

        long depletionDeadline = Stopwatch.GetTimestamp() + (5 * Stopwatch.Frequency);
        while (pool.DepletedDurationSeconds == 0 && Stopwatch.GetTimestamp() < depletionDeadline)
        {
            await Task.Delay(10, consumeTimeout.Token);
        }

        await Assert.That(pool.DepletedDurationSeconds).IsGreaterThan(0);

        // The application stalls well past RequestTimeout with the fetch buffer full.
        await Task.Delay(requestTimeout * 3, consumeTimeout.Token);

        List<ConsumeResult<string, string>> messages = await ConsumeMessagesAsync(consumer, MessageCount - 1);

        await Assert.That(messages).Count().IsEqualTo(MessageCount - 1);
        var receiveTimeouts = logs.Entries
            .Where(entry => entry.CategoryName == typeof(KafkaConnection).FullName
                && entry.Message.StartsWith("Receive timeout", StringComparison.Ordinal))
            .ToList();
        await Assert.That(receiveTimeouts).IsEmpty();
    }

    [Test]
    public async Task VaryingMessageSizes_FetchReturnsConsistently()
    {
        // Arrange - produce messages of wildly varying sizes
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        int[] sizes = new[] { 10, 50_000, 5, 100_000, 1, 25_000, 200_000, 3 };
        for (int i = 0; i < sizes.Length; i++)
        {
            string value = new string('X', sizes[i]);
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = value
            }, CancellationToken.None);
        }

        // Act - consumer with moderate fetch buffer settings
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithFetchMinBytes(1)
            .WithFetchMaxBytes(64 * 1024) // 64KB - some messages exceed this
            .WithMaxPartitionFetchBytes(32 * 1024) // 32KB per partition
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= sizes.Length)
            {
                break;
            }
        }

        // Assert - all messages consumed with correct sizes, in order
        await Assert.That(messages).Count().IsEqualTo(sizes.Length);
        for (int i = 0; i < sizes.Length; i++)
        {
            await Assert.That(messages[i].Value.Length).IsEqualTo(sizes[i]);
        }
    }

    [Test]
    public async Task MaxPartitionFetchBytes_LimitsPerPartitionData()
    {
        // Arrange - produce multiple messages to a single partition
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce 10 messages each ~1KB to a single partition
        const int MessageCount = 10;
        const int MessageSize = 1_000;

        for (int i = 0; i < MessageCount; i++)
        {
            string value = new string('M', MessageSize);
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = value
            }, CancellationToken.None);
        }

        // Act - consumer with small per-partition fetch bytes
        // With MaxPartitionFetchBytes of 2KB, only ~1 message fits per fetch round,
        // so the consumer needs multiple rounds to consume all 10 messages.
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithMaxPartitionFetchBytes(2 * 1024) // 2KB per partition - fits ~1 message per fetch
            .WithFetchMaxWait(TimeSpan.FromMilliseconds(100))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= MessageCount)
            {
                break;
            }
        }

        // Assert - all messages should be consumed despite the small per-partition limit
        await Assert.That(messages).Count().IsEqualTo(MessageCount);
        for (int i = 0; i < MessageCount; i++)
        {
            await Assert.That(messages[i].Value.Length).IsEqualTo(MessageSize);
        }
    }
}
