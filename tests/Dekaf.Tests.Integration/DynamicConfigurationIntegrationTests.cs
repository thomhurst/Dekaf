using System.Diagnostics;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Integration;

[Category("Admin")]
[Category("Producer")]
[NotInParallel("RackAwareKafkaContainer")]
[ClassDataSource<RackAwareKafkaContainer>(Shared = SharedType.PerTestSession)]
public sealed class DynamicConfigurationIntegrationTests(RackAwareKafkaContainer kafka)
{
    private const int SmallMessageSize = 1_024;
    private const int LargeMessageSize = 600 * 1_024;
    private const int LowMaxMessageBytes = 256 * 1_024;
    private const int HighMaxMessageBytes = 1_024 * 1_024;

    [Test]
    [Timeout(120_000)]
    public async Task Admin_IncrementalAlterConfigs_VisibleToDescribeConfigs(
        CancellationToken cancellationToken)
    {
        string topic = await CreateTopicAsync(HighMaxMessageBytes, cancellationToken).ConfigureAwait(false);
        await using IAdminClient admin = kafka.CreateAdminClient();

        await SetTopicConfigAsync(
            admin,
            topic,
            "max.message.bytes",
            LowMaxMessageBytes.ToString(),
            cancellationToken).ConfigureAwait(false);

        string? value = await GetTopicConfigAsync(
            admin,
            topic,
            "max.message.bytes",
            cancellationToken).ConfigureAwait(false);
        await Assert.That(value).IsEqualTo(LowMaxMessageBytes.ToString());
    }

    [Test]
    [Timeout(120_000)]
    public async Task Producer_MaxMessageBytesLoweredMidRun_OversizedRecordsFailCleanly_UndersizedContinue(
        CancellationToken cancellationToken)
    {
        string topic = await CreateTopicAsync(HighMaxMessageBytes, cancellationToken).ConfigureAwait(false);
        await using IKafkaProducer<byte[], byte[]> producer = await CreateByteProducerAsync(cancellationToken).ConfigureAwait(false);
        await using IAdminClient admin = kafka.CreateAdminClient();
        byte[] largeMessage = new byte[LargeMessageSize];
        byte[] smallMessage = new byte[SmallMessageSize];

        RecordMetadata initial = await producer.ProduceAsync(topic, null, largeMessage, cancellationToken)
            .ConfigureAwait(false);
        await SetTopicConfigAsync(
            admin,
            topic,
            "max.message.bytes",
            LowMaxMessageBytes.ToString(),
            cancellationToken).ConfigureAwait(false);

        // DescribeConfigs reflects the lowered limit before the partition leader applies it to
        // produce validation (mirror of the raised-limit test, which uses
        // ProduceUntilAcceptedAsync for the same reason), so early oversized produces can still
        // be accepted — observed in CI runs 29989622316 and 30006038369. Retry until the leader
        // rejects the oversized record while its concurrently produced undersized partner keeps
        // being delivered; each accepted pair is a real append and shifts later offsets.
        var stopwatch = Stopwatch.StartNew();
        int acceptedPairs = 0;
        ProduceException exception;
        RecordMetadata valid;
        while (true)
        {
            Task<RecordMetadata> oversizedTask = producer.ProduceAsync(topic, null, largeMessage, cancellationToken).AsTask();
            Task<RecordMetadata> validTask = producer.ProduceAsync(topic, null, smallMessage, cancellationToken).AsTask();
            try
            {
                await oversizedTask.ConfigureAwait(false);
                await validTask.ConfigureAwait(false);
                acceptedPairs++;
                if (stopwatch.Elapsed >= TimeSpan.FromSeconds(15))
                {
                    throw new TimeoutException(
                        "Broker did not enforce the lowered max.message.bytes within 15 seconds.");
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
            catch (ProduceException produceException)
            {
                exception = produceException;
                valid = await validTask.ConfigureAwait(false);
                break;
            }
        }

        RecordMetadata sentinel = await producer.ProduceAsync(topic, null, smallMessage, cancellationToken)
            .ConfigureAwait(false);

        long expectedValidOffset = 1 + acceptedPairs * 2L;
        await Assert.That(initial.Offset).IsEqualTo(0);
        await Assert.That(exception.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(exception.Topic).IsEqualTo(topic);
        await Assert.That(exception.Partition).IsEqualTo(0);
        await Assert.That(valid.Offset).IsEqualTo(expectedValidOffset);
        await Assert.That(sentinel.Offset).IsEqualTo(expectedValidOffset + 1);

        var expectedSizes = new List<int> { LargeMessageSize };
        for (int pair = 0; pair < acceptedPairs; pair++)
        {
            expectedSizes.Add(LargeMessageSize);
            expectedSizes.Add(SmallMessageSize);
        }

        expectedSizes.Add(SmallMessageSize);
        expectedSizes.Add(SmallMessageSize);
        await AssertRecordSizesAsync(topic, expectedSizes, cancellationToken).ConfigureAwait(false);
    }

    [Test]
    [Timeout(120_000)]
    public async Task Producer_MaxMessageBytesRaisedMidRun_LargerRecordsAccepted(
        CancellationToken cancellationToken)
    {
        string topic = await CreateTopicAsync(LowMaxMessageBytes, cancellationToken).ConfigureAwait(false);
        await using IKafkaProducer<byte[], byte[]> producer = await CreateByteProducerAsync(cancellationToken).ConfigureAwait(false);
        await using IAdminClient admin = kafka.CreateAdminClient();
        byte[] largeMessage = new byte[LargeMessageSize];

        ProduceException? exception = await Assert.That(async () =>
                await producer.ProduceAsync(topic, null, largeMessage, cancellationToken).ConfigureAwait(false))
            .Throws<ProduceException>();
        await SetTopicConfigAsync(
            admin,
            topic,
            "max.message.bytes",
            HighMaxMessageBytes.ToString(),
            cancellationToken).ConfigureAwait(false);

        // DescribeConfigs reflects the raised limit before the partition leader applies it to
        // produce validation, so the first large produce can still be rejected. Rejected records
        // are never appended, which keeps the accepted record's expected offset at 0.
        RecordMetadata accepted = await ProduceUntilAcceptedAsync(producer, topic, largeMessage, cancellationToken)
            .ConfigureAwait(false);

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(accepted.Offset).IsEqualTo(0);
        await AssertRecordSizesAsync(topic, [LargeMessageSize], cancellationToken).ConfigureAwait(false);
    }

    [Test]
    [Timeout(120_000)]
    public async Task Topic_MinInsyncRaisedMidRun_AcksAllReactsCorrectly(
        CancellationToken cancellationToken)
    {
        const int StoppedFollowerId = 2;
        string topic = await kafka.CreateReplicatedTopicAsync(minInSyncReplicas: 1).ConfigureAwait(false);
        using var logs = new CapturingLoggerProvider();
        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder => builder
            .SetMinimumLevel(LogLevel.Debug)
            .AddProvider(logs));
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId($"dynamic-min-isr-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithIdempotence(true)
            .WithRequestTimeout(TimeSpan.FromSeconds(1))
            .WithDeliveryTimeout(TimeSpan.FromSeconds(4))
            .WithReconnectBackoff(TimeSpan.FromMilliseconds(50))
            .WithReconnectBackoffMax(TimeSpan.FromMilliseconds(250))
            .WithLoggerFactory(loggerFactory)
            .BuildAsync(cancellationToken).ConfigureAwait(false);
        await using IAdminClient admin = kafka.CreateAdminClient();

        bool followerStopped = false;
        try
        {
            RecordMetadata initial = await producer.ProduceAsync(topic, "0", "0", cancellationToken).ConfigureAwait(false);
            await kafka.StopBrokerAsync(StoppedFollowerId, cancellationToken).ConfigureAwait(false);
            followerStopped = true;
            await kafka.WaitForInSyncReplicasAsync(topic, 2, cancellationToken).ConfigureAwait(false);
            RecordMetadata beforeRaise = await producer.ProduceAsync(topic, "1", "1", cancellationToken)
                .ConfigureAwait(false);

            await SetTopicConfigAsync(
                admin,
                topic,
                "min.insync.replicas",
                "3",
                cancellationToken).ConfigureAwait(false);
            MinIsrFailure failure = await WaitForMinIsrFailureAsync(
                producer,
                topic,
                beforeRaise.Offset,
                cancellationToken).ConfigureAwait(false);
            ErrorCode? replicaError = GetReplicaError(logs);

            await SetTopicConfigAsync(
                admin,
                topic,
                "min.insync.replicas",
                "2",
                cancellationToken).ConfigureAwait(false);
            RecordMetadata recovered = await WaitForProduceSuccessAsync(
                producer,
                topic,
                failure.NextValue,
                cancellationToken).ConfigureAwait(false);

            await Assert.That(initial.Offset).IsEqualTo(0);
            await Assert.That(beforeRaise.Offset).IsEqualTo(1);
            await Assert.That(failure.Exception.TimeoutKind).IsEqualTo(TimeoutKind.Delivery);
            await Assert.That(replicaError).IsEqualTo(ErrorCode.NotEnoughReplicas);
            await Assert.That(replicaError!.Value.IsRetriable()).IsTrue();
            // A delivery timeout is ambiguous: the broker may have appended the idempotent
            // record without returning a successful response. Recovery must therefore resume
            // at either the next offset or one offset after that single timed-out record.
            await Assert.That(recovered.Offset)
                .IsBetween(failure.LastSuccessfulOffset + 1, failure.LastSuccessfulOffset + 2);
        }
        finally
        {
            if (followerStopped)
            {
                await kafka.StartBrokersAsync([StoppedFollowerId], CancellationToken.None).ConfigureAwait(false);
                await kafka.WaitForInSyncReplicasAsync(topic, 3, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task<string> CreateTopicAsync(int maxMessageBytes, CancellationToken cancellationToken)
    {
        string topic = $"dynamic-config-{Guid.NewGuid():N}";
        await using IAdminClient admin = kafka.CreateAdminClient();
        await admin.CreateTopicsAsync([
            new NewTopic
            {
                Name = topic,
                NumPartitions = 1,
                ReplicationFactor = 1,
                Configs = new Dictionary<string, string>
                {
                    ["max.message.bytes"] = maxMessageBytes.ToString(),
                    ["min.insync.replicas"] = "1"
                }
            }
        ], cancellationToken: cancellationToken).ConfigureAwait(false);
        return topic;
    }

    private async Task<IKafkaProducer<byte[], byte[]>> CreateByteProducerAsync(
        CancellationToken cancellationToken)
    {
        return await Kafka.CreateProducer<byte[], byte[]>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId($"dynamic-max-message-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithBatchSize(HighMaxMessageBytes)
            .WithMaxRequestSize(HighMaxMessageBytes * 2)
            .WithLinger(TimeSpan.FromMilliseconds(100))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<RecordMetadata> ProduceUntilAcceptedAsync(
        IKafkaProducer<byte[], byte[]> producer,
        string topic,
        byte[] message,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return await producer.ProduceAsync(topic, null, message, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ProduceException exception) when (exception.ErrorCode == ErrorCode.MessageTooLarge
                    && stopwatch.Elapsed < TimeSpan.FromSeconds(15))
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task SetTopicConfigAsync(
        IAdminClient admin,
        string topic,
        string name,
        string value,
        CancellationToken cancellationToken)
    {
        var resource = ConfigResource.Topic(topic);
        await admin.IncrementalAlterConfigsAsync(
            new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
            {
                [resource] = [ConfigAlter.Set(name, value)]
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await WaitForTopicConfigAsync(
            admin,
            resource,
            name,
            value,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task WaitForTopicConfigAsync(
        IAdminClient admin,
        ConfigResource resource,
        string name,
        string expected,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        string? actual = null;
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(15))
        {
            actual = await GetTopicConfigAsync(admin, resource, name, cancellationToken).ConfigureAwait(false);
            if (actual == expected)
            {
                return;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException($"Topic config '{name}' was '{actual}', expected '{expected}'.");
    }

    private static Task<string?> GetTopicConfigAsync(
        IAdminClient admin,
        string topic,
        string name,
        CancellationToken cancellationToken)
    {
        return GetTopicConfigAsync(admin, ConfigResource.Topic(topic), name, cancellationToken);
    }

    private static async Task<string?> GetTopicConfigAsync(
        IAdminClient admin,
        ConfigResource resource,
        string name,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> configs = await admin.DescribeConfigsAsync([resource], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return configs[resource].First(entry => entry.Name == name).Value;
    }

    private async Task AssertRecordSizesAsync(
        string topic,
        IReadOnlyList<int> expectedSizes,
        CancellationToken cancellationToken)
    {
        await using IKafkaConsumer<byte[], byte[]> consumer = await Kafka.CreateConsumer<byte[], byte[]>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithGroupId($"dynamic-config-oracle-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken).ConfigureAwait(false);
        consumer.Assign(new TopicPartition(topic, 0));

        for (int index = 0; index < expectedSizes.Count; index++)
        {
            ConsumeResult<byte[], byte[]>? record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(15), cancellationToken)
                .ConfigureAwait(false);
            if (record is null)
            {
                throw new TimeoutException($"Consumed {index} of {expectedSizes.Count} expected records.");
            }

            await Assert.That(record.Value.Offset).IsEqualTo(index);
            await Assert.That(record.Value.Value.Length).IsEqualTo(expectedSizes[index]);
        }

        ConsumeResult<byte[], byte[]>? unexpected = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1), cancellationToken)
            .ConfigureAwait(false);
        await Assert.That(unexpected).IsNull();
    }

    private static async Task<MinIsrFailure> WaitForMinIsrFailureAsync(
        IKafkaProducer<string, string> producer,
        string topic,
        long initialOffset,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        int value = checked((int)(initialOffset + 1));
        long lastSuccessfulOffset = initialOffset;
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(15))
        {
            string payload = value.ToString();
            try
            {
                RecordMetadata metadata = await producer.ProduceAsync(topic, payload, payload, cancellationToken)
                    .ConfigureAwait(false);
                lastSuccessfulOffset = metadata.Offset;
                value++;
            }
            catch (KafkaTimeoutException exception)
            {
                return new MinIsrFailure(exception, lastSuccessfulOffset, value);
            }
        }

        throw new TimeoutException("Broker did not enforce the raised min.insync.replicas within 15 seconds.");
    }

    private static async Task<RecordMetadata> WaitForProduceSuccessAsync(
        IKafkaProducer<string, string> producer,
        string topic,
        int value,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        string payload = value.ToString();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(15))
        {
            try
            {
                return await producer.ProduceAsync(topic, payload, payload, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (KafkaTimeoutException)
            {
                // DescribeConfigs can lead the partition leader's runtime view briefly.
            }
        }

        throw new TimeoutException("Producer did not recover after lowering min.insync.replicas within 15 seconds.");
    }

    private static ErrorCode? GetReplicaError(CapturingLoggerProvider logs)
    {
        foreach (CapturedLogEntry entry in logs.Entries)
        {
            if (entry.TryGetProperty<ErrorCode>("ErrorCode", out ErrorCode errorCode)
                && errorCode is ErrorCode.NotEnoughReplicas or ErrorCode.NotEnoughReplicasAfterAppend)
            {
                return errorCode;
            }
        }

        return null;
    }

    private sealed record MinIsrFailure(
        KafkaTimeoutException Exception,
        long LastSuccessfulOffset,
        int NextValue);
}
