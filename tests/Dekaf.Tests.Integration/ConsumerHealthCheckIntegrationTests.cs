using Dekaf.Consumer;
using Dekaf.Extensions.HealthChecks;
using Dekaf.Producer;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Dekaf.Tests.Integration;

[Category("Consumer")]
[Category("HealthChecks")]
public sealed class ConsumerHealthCheckIntegrationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task MoreConsumersThanPartitions_UnassignedMemberRemainsHealthy()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string groupId = $"health-check-standby-{Guid.NewGuid():N}";

        await using IKafkaConsumer<string, string> first = await CreateConsumerAsync("health-check-first", groupId);
        await using IKafkaConsumer<string, string> second = await CreateConsumerAsync("health-check-second", groupId);
        first.Subscribe(topic);
        second.Subscribe(topic);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task firstPoll = ConsumeUntilCancelledAsync(first, cancellation.Token);
        Task secondPoll = ConsumeUntilCancelledAsync(second, cancellation.Token);

        try
        {
            await WaitForConditionAsync(
                () => HasConfirmedHeartbeat(first) &&
                      HasConfirmedHeartbeat(second) &&
                      first.Assignment.Count + second.Assignment.Count == 1,
                TimeSpan.FromSeconds(20),
                description: "both consumers to join with one standby member");

            IKafkaConsumer<string, string> standby = first.Assignment.Count == 0 ? first : second;
            var healthCheck = new DekafConsumerHealthCheck<string, string>(
                standby,
                new DekafConsumerHealthCheckOptions());

            HealthCheckResult result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

            await Assert.That(standby.Assignment).IsEmpty();
            await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
            await Assert.That(result.Data["ConsumerState"]).IsEqualTo("Standby");
        }
        finally
        {
            await cancellation.CancelAsync();
            await Task.WhenAll(firstPoll, secondPoll);
        }
    }

    [Test]
    [Timeout(120_000)]
    [Arguments(OffsetCommitMode.Auto)]
    [Arguments(OffsetCommitMode.Manual)]
    public async Task HealthCheckAndLag_DuringRead_DoNotDisturbTheRead(
        OffsetCommitMode commitMode,
        CancellationToken cancellationToken)
    {
        const int partitionCount = 2;
        const int messagesPerPartition = 5_000;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: partitionCount);
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers)
                         .BuildAsync(cancellationToken))
        {
            var deliveries = new List<Task>(partitionCount * messagesPerPartition);
            for (int i = 0; i < partitionCount * messagesPerPartition; i++)
            {
                deliveries.Add(producer.ProduceAsync(
                    new ProducerMessage<string, string>
                    {
                        Topic = topic,
                        Partition = i % partitionCount,
                        Value = "value"
                    },
                    cancellationToken).AsTask());
            }

            await Task.WhenAll(deliveries);
        }

        // Small fetches, so that the read changes its queue of fetched records often.
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"health-check-read-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(commitMode)
            .WithMaxPartitionFetchBytes(1024)
            .BuildAsync(cancellationToken);
        TopicPartition[] partitions = [new(topic, 0), new(topic, 1)];
        consumer.Partitions.Assign(partitions);
        var healthCheck = new DekafConsumerHealthCheck<string, string>(
            consumer,
            new DekafConsumerHealthCheckOptions
            {
                DegradedThreshold = long.MaxValue - 1,
                UnhealthyThreshold = long.MaxValue
            });

        long[] next = new long[partitionCount];
        Task reading = Task.Run(ReadAllAsync, cancellationToken);
        int checks = 0;
        while (!reading.IsCompleted)
        {
            HealthCheckResult result = await healthCheck.CheckHealthAsync(new HealthCheckContext(), cancellationToken);
            await Assert.That(result.Exception).IsNull();
            await Assert.That(result.Status).IsNotEqualTo(HealthStatus.Unhealthy);
            foreach (TopicPartition partition in partitions)
            {
                _ = consumer.GetCurrentLag(partition);
                await consumer.QueryCurrentLagAsync(partition, cancellationToken);
            }

            checks++;
        }

        await reading;
        await Assert.That(checks).IsGreaterThan(0);
        foreach (TopicPartition partition in partitions)
        {
            await Assert.That(consumer.Positions.GetPosition(partition)).IsEqualTo(messagesPerPartition);
            await Assert.That(await consumer.QueryCurrentLagAsync(partition, cancellationToken)).IsEqualTo(0);
        }

        async Task ReadAllAsync()
        {
            int remaining = partitionCount * messagesPerPartition;
            await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(cancellationToken))
            {
                // Every record arrives once and in order.
                await Assert.That(record.Offset).IsEqualTo(next[record.Partition]);
                next[record.Partition]++;
                if (--remaining == 0)
                {
                    return;
                }
            }
        }
    }

    private async Task<IKafkaConsumer<string, string>> CreateConsumerAsync(string clientId, string groupId)
    {
        return await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId(clientId)
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromSeconds(10))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
    }

    private static async Task ConsumeUntilCancelledAsync(
        IKafkaConsumer<string, string> consumer,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cancellationToken))
            {
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static bool HasConfirmedHeartbeat(IKafkaConsumer<string, string> consumer)
    {
        ConsumerGroupLiveness liveness = ((IConsumerGroupLiveness)consumer).GroupLiveness;
        return liveness.IsJoined && liveness.TimeSinceLastHeartbeat is not null;
    }
}
