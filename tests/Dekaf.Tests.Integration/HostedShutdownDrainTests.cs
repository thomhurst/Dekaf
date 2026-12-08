using System.Collections.Concurrent;
using System.Diagnostics;
using Dekaf.Consumer;
using Dekaf.Extensions.Hosting;
using Dekaf.Producer;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Tests.Integration;

/// <summary>
/// The shutdown drain of <see cref="KafkaConsumerService{TKey, TValue}"/> processes the records the
/// consumer has fetched and does not fetch more.
/// </summary>
[Category("Messaging")]
public sealed class HostedShutdownDrainTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(1)]
    [Arguments(100_000)]
    [Timeout(120_000)]
    public async Task StopAsync_WhileRecordsKeepArriving_StopsEarlyAndRestartContinuesWithoutGap(
        int queuedMinMessages, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"hosted-drain-{Guid.NewGuid():N}";
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync(cancellationToken);
        using var stopProducing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task producing = ProduceUntilCancelledAsync(producer, topic, stopProducing.Token);

        try
        {
            CountingConsumerService first = await StartServiceAsync(topic, group, queuedMinMessages, cancellationToken);
            TimeSpan stopTime;
            try
            {
                await first.WaitForCountAsync(100, cancellationToken);
                long stopStarted = Stopwatch.GetTimestamp();
                await first.StopAsync(cancellationToken);
                stopTime = Stopwatch.GetElapsedTime(stopStarted);
            }
            finally
            {
                await first.DisposeAsync();
            }

            await Assert.That(stopTime).IsLessThan(TimeSpan.FromSeconds(10));
            long[] firstOffsets = [.. first.Offsets];
            await Assert.That(firstOffsets.SequenceEqual(Enumerable.Range(0, firstOffsets.Length).Select(i => (long)i)))
                .IsTrue();

            CountingConsumerService second = await StartServiceAsync(topic, group, queuedMinMessages, cancellationToken);
            try
            {
                await second.WaitForCountAsync(50, cancellationToken);
                await second.StopAsync(cancellationToken);
            }
            finally
            {
                await second.DisposeAsync();
            }

            // The drained records were committed and nothing after them was skipped.
            long[] secondOffsets = [.. second.Offsets];
            await Assert.That(secondOffsets.SequenceEqual(
                    Enumerable.Range(firstOffsets.Length, secondOffsets.Length).Select(i => (long)i)))
                .IsTrue();
        }
        finally
        {
            stopProducing.Cancel();
            await producing;
        }
    }

    private static async Task ProduceUntilCancelledAsync(
        IKafkaProducer<string, string> producer, string topic, CancellationToken cancellationToken)
    {
        int produced = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await producer.ProduceAsync(topic, "key", $"value-{produced}", cancellationToken);
                produced++;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The test ended.
        }
    }

    private async Task<CountingConsumerService> StartServiceAsync(
        string topic, string group, int queuedMinMessages, CancellationToken cancellationToken)
    {
        IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(group)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithQueuedMinMessages(queuedMinMessages)
            .BuildAsync(cancellationToken);
        var service = new CountingConsumerService(consumer, topic);
        await service.StartAsync(cancellationToken);
        return service;
    }

    private sealed class CountingConsumerService(IKafkaConsumer<string, string> consumer, string topic)
        : KafkaConsumerService<string, string>(consumer, NullLogger.Instance)
    {
        private readonly SemaphoreSlim _processed = new(0);

        internal ConcurrentQueue<long> Offsets
        {
            get;
        } = new();

        protected override IEnumerable<string> Topics => [topic];

        internal async Task WaitForCountAsync(int count, CancellationToken cancellationToken)
        {
            for (int i = 0; i < count; i++)
            {
                await _processed.WaitAsync(cancellationToken);
            }
        }

        protected override ValueTask ProcessAsync(
            ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            Offsets.Enqueue(result.Offset);
            _processed.Release();
            return ValueTask.CompletedTask;
        }
    }
}
