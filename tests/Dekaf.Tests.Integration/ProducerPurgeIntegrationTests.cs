using System.Collections.Concurrent;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

[Category("Producer")]
[NotInParallel("ProducerHealthKafkaContainer")]
[ClassDataSource<ProducerHealthKafkaContainer>(Shared = SharedType.PerTestSession)]
public sealed class ProducerPurgeIntegrationTests(ProducerHealthKafkaContainer kafka)
{
    [Test]
    [Arguments(PurgeOptions.Queue)]
    [Arguments(PurgeOptions.InFlight)]
    [Arguments(PurgeOptions.All)]
    [Timeout(90_000)]
    public async Task Purge_CompletesOnceAndProducerRemainsUsable(PurgeOptions options, CancellationToken cancellationToken)
    {
        string topic = await kafka.CreateTestTopicAsync();
        var interceptor = new OutcomeRecordingInterceptor();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers).WithAcks(Acks.All).AddInterceptor(interceptor)
            .WithIdempotence(true).WithConnectionsPerBroker(1).WithoutAdaptiveConnections().WithLinger(TimeSpan.FromSeconds(30))
            .WithBatchSize(1024 * 1024).WithDeliveryTimeout(TimeSpan.FromSeconds(60))
            .BuildAsync(cancellationToken);
        Task<RecordMetadata> warmup = producer.ProduceAsync(topic, "warmup", "warmup", cancellationToken).AsTask();
        await producer.FlushAsync(cancellationToken);
        await warmup;
        var status = (IKafkaClientStatusProvider)producer;
        int callbackCount = 0;
        var callback = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? flush = null;
        await kafka.SetPausedAsync(true);
        try
        {
            await producer.FireAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "purged",
                Value = "purged"
            }, (_, exception) =>
            {
                Interlocked.Increment(ref callbackCount);
                callback.TrySetResult(exception);
            });
            Task<RecordMetadata>? awaited = null;
            if (options != PurgeOptions.Queue)
            {
                // Not in the queue case: an awaited append seals the batch, which then leaves the queue.
                awaited = producer.ProduceAsync(topic, "purged", "purged", cancellationToken).AsTask();
                flush = producer.FlushAsync(cancellationToken).AsTask();
                await TestWait.WaitForConditionAsync(
                    () => Task.FromResult(status.GetStatus()),
                    snapshot => snapshot.Producer!.Value.InFlightBatchCount > 0
                        && snapshot.Producer.Value.QueuedBatchCount == 0
                        // BrokerSender releases the accumulator reservation after writing the frame.
                        && snapshot.Producer.Value.BufferedBytes == 0,
                    maxRetries: 10, initialDelayMs: 100,
                    description: "batch leaves the queue and its frame is written while the broker is paused",
                    formatObserved: snapshot => $"{snapshot.Producer}");
            }
            else
            {
                await Assert.That(status.GetStatus().Producer!.Value.UnsealedBatchCount).IsGreaterThan(0);
                await Assert.That(status.GetStatus().Producer!.Value.InFlightBatchCount).IsEqualTo(0);
            }

            await producer.PurgeAsync(options, cancellationToken);
            Exception? failure = await callback.Task.WaitAsync(cancellationToken);
            await Assert.That(failure).IsTypeOf<ProduceException>();
            await Assert.That(((ProduceException)failure!).Kind).IsEqualTo(ProduceErrorKind.Purged);
            await Assert.That(Volatile.Read(ref callbackCount)).IsEqualTo(1);
            if (awaited is not null)
            {
                ProduceException? awaitedFailure = await Assert.ThrowsAsync<ProduceException>(async () => await awaited);
                await Assert.That(interceptor.Outcomes.Count).IsEqualTo(3);
                await Assert.That(interceptor.Outcomes.Last()).IsSameReferenceAs(awaitedFailure);
            }
        }
        finally
        {
            await kafka.SetPausedAsync(false);
            if (flush is not null)
            {
                await flush.WaitAsync(cancellationToken);
            }
        }

        // A later acknowledgement for the purged batch must not complete its callback again
        // or break the next idempotent sequence. Flush also waits for buffer reclamation.
        Task<RecordMetadata> after = producer.ProduceAsync(topic, "after", "after", cancellationToken).AsTask();
        await producer.FlushAsync(cancellationToken);
        await after;
        await TestWait.WaitForConditionAsync(() => status.GetStatus().Producer!.Value.BufferedBytes == 0,
            TimeSpan.FromSeconds(10), description: "purged producer releases its reservations");
        await Assert.That(Volatile.Read(ref callbackCount)).IsEqualTo(1);

        // Warmup, the purged records and "after": the late response is not reported (#4668).
        int purgedCount = options == PurgeOptions.Queue ? 1 : 2;
        await TestWait.WaitForConditionAsync(() => interceptor.Outcomes.Count >= 2 + purgedCount,
            TimeSpan.FromSeconds(10), description: "interceptor sees the last acknowledgement");
        await Assert.That(interceptor.Outcomes.Count).IsEqualTo(2 + purgedCount);
        await Assert.That(interceptor.Outcomes.Count(static outcome => outcome is not null)).IsEqualTo(purgedCount);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers).WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .BuildAsync(cancellationToken);
        consumer.Assign(new TopicPartition(topic, 0));
        var values = new List<string>();
        while (!values.Contains("after"))
        {
            ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(10), cancellationToken);
            await Assert.That(record).IsNotNull();
            values.Add(record!.Value.Value);
        }

        await Assert.That(values.Count(value => value == "after")).IsEqualTo(1);
        if (options == PurgeOptions.Queue)
        {
            await Assert.That(values).IsEquivalentTo(["warmup", "after"], StringComparer.Ordinal);
        }
    }

    /// <summary>A flush waits for the delivery handlers that a purge on another thread is calling (#4732).</summary>
    [Test]
    [Arguments(PurgeOptions.Queue)]
    [Arguments(PurgeOptions.InFlight)]
    [Timeout(90_000)]
    public async Task Purge_FlushWaitsForDeliveryHandler(PurgeOptions options, CancellationToken cancellationToken)
    {
        string topic = await kafka.CreateTestTopicAsync();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers).WithAcks(Acks.All)
            .WithConnectionsPerBroker(1).WithoutAdaptiveConnections().WithLinger(TimeSpan.FromSeconds(30))
            .WithBatchSize(1024 * 1024).WithDeliveryTimeout(TimeSpan.FromSeconds(60))
            .BuildAsync(cancellationToken);
        Task<RecordMetadata> warmup = producer.ProduceAsync(topic, "warmup", "warmup", cancellationToken).AsTask();
        await producer.FlushAsync(cancellationToken);
        await warmup;
        var status = (IKafkaClientStatusProvider)producer;
        using var releaseHandler = new ManualResetEventSlim();
        var handlerEntered = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task purge = Task.CompletedTask;
        Task flush = Task.CompletedTask;
        await kafka.SetPausedAsync(true);
        try
        {
            await producer.FireAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "purged",
                Value = "purged"
            }, (_, exception) =>
            {
                handlerEntered.TrySetResult(exception);
                releaseHandler.Wait(cancellationToken);
            });

            Task sealingFlush = Task.CompletedTask;
            if (options == PurgeOptions.InFlight)
            {
                sealingFlush = producer.FlushAsync(cancellationToken).AsTask();
                await TestWait.WaitForConditionAsync(
                    () => status.GetStatus().Producer!.Value is { InFlightBatchCount: > 0, QueuedBatchCount: 0 },
                    TimeSpan.FromSeconds(10), description: "batch leaves the queue while the broker is paused");
            }

            purge = Task.Run(async () => await producer.PurgeAsync(options, cancellationToken), cancellationToken);
            Exception? failure = await handlerEntered.Task.WaitAsync(cancellationToken);
            await Assert.That(failure).IsTypeOf<ProduceException>();

            flush = Task.WhenAll(sealingFlush, producer.FlushAsync(cancellationToken).AsTask());
            await Assert.That(flush.IsCompleted).IsFalse();
            if (options == PurgeOptions.InFlight)
            {
                await Assert.That(sealingFlush.IsCompleted).IsFalse();
            }
        }
        finally
        {
            releaseHandler.Set();
            await kafka.SetPausedAsync(false);
            await purge.WaitAsync(cancellationToken);
        }

        await flush.WaitAsync(cancellationToken);

        Task<RecordMetadata> after = producer.ProduceAsync(topic, "after", "after", cancellationToken).AsTask();
        await producer.FlushAsync(cancellationToken);
        await after;
        await Assert.That(status.GetStatus().Producer!.Value.InFlightBatchCount).IsEqualTo(0);
    }

    private sealed class OutcomeRecordingInterceptor : IProducerInterceptor<string, string>
    {
        public ConcurrentQueue<Exception?> Outcomes
        {
            get;
        } = new();

        public ProducerMessage<string, string> OnSend(ProducerMessage<string, string> message)
        {
            return message;
        }

        public void OnAcknowledgement(RecordMetadata metadata, Exception? exception)
        {
            Outcomes.Enqueue(exception);
        }
    }
}

[Category("Transaction")]
public sealed class TransactionalPurgeIntegrationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(PurgeOptions.Queue)]
    [Arguments(PurgeOptions.InFlight)]
    [Arguments(PurgeOptions.All)]
    public async Task ActiveTransaction_RejectsPurgeAndCanStillCommit(PurgeOptions options, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"purge-transaction-{Guid.NewGuid():N}")
            .BuildAsync(cancellationToken);
        await producer.InitTransactionsAsync(cancellationToken);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "committed"
        }, cancellationToken);
        await Assert.That(async () => await producer.PurgeAsync(options, cancellationToken))
            .Throws<InvalidOperationException>();
        await transaction.CommitAsync(cancellationToken);
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(Dekaf.Protocol.Messages.IsolationLevel.ReadCommitted).BuildAsync(cancellationToken);
        consumer.Assign(new TopicPartition(topic, 0));
        ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(10), cancellationToken);
        await Assert.That(record).IsNotNull();
        await Assert.That(record!.Value.Value).IsEqualTo("committed");
    }
}
