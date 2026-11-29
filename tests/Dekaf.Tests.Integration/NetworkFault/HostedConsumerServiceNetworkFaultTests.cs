using System.Collections.Concurrent;
using Dekaf.Consumer;
using Dekaf.Extensions.Hosting;
using Dekaf.Producer;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Integration.NetworkFault;

/// <summary>
/// Hosted consumer service behaviour when the broker is unreachable while the service starts.
/// Faults go through the consumer proxy only; records are seeded through the producer proxy.
/// </summary>
[ClassDataSource<TransactionFaultKafkaContainer>(Shared = SharedType.PerTestSession)]
[Category("NetworkPartition")]
[NotInParallel("TransactionFaultKafkaContainer")]
public sealed class HostedConsumerServiceNetworkFaultTests(TransactionFaultKafkaContainer kafka)
{
    private static readonly TimeSpan s_testTimeout = TimeSpan.FromMinutes(3);

    [Test]
    public async Task BrokerUnreachableAtStartup_RestartsInsteadOfFaultingAndConsumesAfterHeal()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        await SeedAsync(topic, "only-value", cancellationToken);

        var restartObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var serviceLogs = new CapturingLoggerProvider(entry =>
        {
            if (entry.LogLevel == LogLevel.Warning && entry.Message.Contains("restart attempt", StringComparison.Ordinal))
            {
                restartObserved.TrySetResult();
            }
        });

        // The consumer is not initialized yet: the service initializes it while the lane is black-holed.
        IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId($"hosted-startup-fault-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithDefaultApiTimeout(TimeSpan.FromSeconds(3))
            .WithConnectionTimeout(TimeSpan.FromSeconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
        await using var service = new RecordingConsumerService(
            consumer,
            serviceLogs.CreateLogger(nameof(RecordingConsumerService)),
            topic,
            new KafkaConsumerServiceOptions
            {
                DrainOnShutdown = false,
                PollRetryBackoff = TimeSpan.FromMilliseconds(500),
                MaxPollRetryBackoff = TimeSpan.FromSeconds(1)
            });

        try
        {
            await kafka.AddTimeoutAsync(ToxiproxyLane.Consumer, cancellationToken);
            await service.StartAsync(cancellationToken);

            // Before the fix, the initialization failure faulted ExecuteTask and stopped the host.
            await restartObserved.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            await Assert.That(service.ExecuteTask!.IsCompleted).IsFalse();
        }
        finally
        {
            await kafka.HealNetworkFaultsAsync(CancellationToken.None);
        }

        string? received = await service.Received.Task.WaitAsync(TimeSpan.FromSeconds(90), cancellationToken);
        await Assert.That(received).IsEqualTo("only-value");

        await service.StopAsync(cancellationToken);
        await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task MemberExpiredWhileRunning_KeepsRunningAndConsumesAfterRejoin()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        string groupId = $"hosted-member-expiry-{Guid.NewGuid():N}";
        await kafka.UseShortGroupSessionAsync(groupId, cancellationToken);
        await SeedAsync(topic, "first", cancellationToken);

        IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithAutoCommitInterval(TimeSpan.FromMilliseconds(200))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
        await using var service = new RecordingConsumerService(
            consumer,
            GlobalTestSetup.GetLoggerFactory().CreateLogger(nameof(RecordingConsumerService)),
            topic,
            new KafkaConsumerServiceOptions
            {
                DrainOnShutdown = false,
                PollRetryBackoff = TimeSpan.FromMilliseconds(500),
                MaxPollRetryBackoff = TimeSpan.FromSeconds(1)
            });

        await service.StartAsync(cancellationToken);
        await service.WaitForAsync("first").WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);

        // The consumer's commits and polls during and right after the outage run under the
        // expired membership; none of them may fault ExecuteTask.
        await kafka.ExpireConsumerMemberAsync(cancellationToken);

        await SeedAsync(topic, "second", cancellationToken);
        await service.WaitForAsync("second").WaitAsync(TimeSpan.FromSeconds(90), cancellationToken);
        await Assert.That(service.ExecuteTask!.IsCompleted).IsFalse();

        await service.StopAsync(cancellationToken);
        await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    }

    private async Task SeedAsync(string topic, string value, CancellationToken cancellationToken)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.ProducerBootstrapServers)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);

        _ = await producer.ProduceAsync(topic, "key", value, cancellationToken);
    }

    private sealed class RecordingConsumerService(
        IKafkaConsumer<string, string> consumer,
        ILogger logger,
        string topic,
        KafkaConsumerServiceOptions options)
        : KafkaConsumerService<string, string>(consumer, logger, serviceOptions: options)
    {
        public TaskCompletionSource<string?> Received
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override IEnumerable<string> Topics => [topic];

        private readonly ConcurrentDictionary<string, TaskCompletionSource> _values = new(StringComparer.Ordinal);

        public Task WaitForAsync(string value)
        {
            return GetSignal(value).Task;
        }

        private TaskCompletionSource GetSignal(string value)
        {
            return _values.GetOrAdd(
                value,
                static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        protected override ValueTask ProcessAsync(
            ConsumeResult<string, string> result,
            CancellationToken cancellationToken)
        {
            Received.TrySetResult(result.Value);
            if (result.Value is not null)
            {
                GetSignal(result.Value).TrySetResult();
            }

            return ValueTask.CompletedTask;
        }
    }
}
