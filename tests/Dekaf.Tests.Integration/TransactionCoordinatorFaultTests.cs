using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Microsoft.Extensions.Logging;
using TUnit.Logging.Microsoft;

namespace Dekaf.Tests.Integration;

[ClassDataSource<TransactionFaultKafkaContainer>(Shared = SharedType.PerTestSession)]
[Category("Transaction")]
[NotInParallel("TransactionFaultKafkaContainer")]
public sealed class TransactionCoordinatorFaultTests(TransactionFaultKafkaContainer kafka)
{
    private static readonly TimeSpan s_testTimeout = TimeSpan.FromMinutes(2);

    [Test]
    public async Task InitTransactions_CoordinatorResponseBeyondMaxBlock_TimesOutAndRecovers()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        await WarmTransactionCoordinatorAsync(cancellationToken);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.ProducerBootstrapServers)
            .WithTransactionalId($"transaction-init-deadline-{Guid.NewGuid():N}")
            .WithMaxBlock(TimeSpan.FromSeconds(2))
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);

        try
        {
            await kafka.AddCoordinatorLatencyAsync(cancellationToken, latencyMs: 8_000);
            var stopwatch = Stopwatch.StartNew();

            KafkaTimeoutException? exception = await Assert.That(() => producer.InitTransactionsAsync(
                    cancellationToken).AsTask())
                .Throws<KafkaTimeoutException>();

            await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
            await Assert.That(stopwatch.Elapsed).IsLessThan(TimeSpan.FromSeconds(4));
        }
        finally
        {
            await kafka.HealCoordinatorAsync(cancellationToken);
        }

        await producer.InitTransactionsAsync(cancellationToken);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        _ = await transaction.ProduceAsync(topic, "recovered-key", "recovered-value", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    [Test]
    public async Task SendOffsets_CoordinatorResponseBeyondMaxBlock_TimesOutAndRecovers()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        await WarmTransactionCoordinatorAsync(cancellationToken);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.ProducerBootstrapServers)
            .WithTransactionalId($"transaction-offset-deadline-{Guid.NewGuid():N}")
            .WithMaxBlock(TimeSpan.FromSeconds(2))
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.InitTransactionsAsync(cancellationToken);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        TopicPartitionOffset[] offsets = new[] { new TopicPartitionOffset(topic, 0, 0) };
        string consumerGroupId = $"transaction-offset-deadline-group-{Guid.NewGuid():N}";

        try
        {
            await kafka.AddCoordinatorLatencyAsync(cancellationToken, latencyMs: 8_000);
            var stopwatch = Stopwatch.StartNew();

            KafkaTimeoutException? exception = await Assert.That(() => transaction.SendOffsetsToTransactionAsync(
                    offsets,
                    consumerGroupId,
                    cancellationToken).AsTask())
                .Throws<KafkaTimeoutException>();

            await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
            await Assert.That(stopwatch.Elapsed).IsLessThan(TimeSpan.FromSeconds(4));
        }
        finally
        {
            await kafka.HealCoordinatorAsync(cancellationToken);
        }

        await transaction.SendOffsetsToTransactionAsync(offsets, consumerGroupId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    [Test]
    public async Task Abort_CoordinatorResponseDelayed_RecoversWithoutVisibility()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();

        await using (IKafkaProducer<string, string> seedProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.ProducerBootstrapServers)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken))
        {
            _ = await seedProducer.ProduceAsync(topic, "seed-key", "seed-value", cancellationToken);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId($"transaction-fault-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        ConsumeResult<string, string>? seed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken);
        await Assert.That(seed).IsNotNull();
        await Assert.That(seed!.Value.Value).IsEqualTo("seed-value");

        var endTxnObserver = new EndTxnRequestObserver();
        using var capturedLogs = new CapturingLoggerProvider(endTxnObserver.Observe);
        using ILoggerFactory producerLoggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddTUnit(TestContext.Current!);
            builder.AddProvider(capturedLogs);
        });

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.ProducerBootstrapServers)
            .WithTransactionalId($"transaction-fault-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithLoggerFactory(producerLoggerFactory)
            .BuildAsync(cancellationToken);
        await producer.InitTransactionsAsync(cancellationToken);

        ITransaction<string, string> transaction = producer.BeginTransaction();
        using var backgroundCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<ConsumeResult<string, string>?>? visibilityTask = null;
        Task? abortTask = null;
        Exception? testFailure = null;
        try
        {
            _ = await transaction.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "aborted-key",
                Value = "aborted-value",
            }, cancellationToken);

            visibilityTask = consumer
                .ConsumeOneAsync(TimeSpan.FromSeconds(30), backgroundCancellation.Token)
                .AsTask();

            await kafka.AddCoordinatorLatencyAsync(cancellationToken);
            abortTask = transaction.AbortAsync(backgroundCancellation.Token).AsTask();

            string endTxnEndpoint = await endTxnObserver.WaitForEndTxnAsync(cancellationToken);
            await Assert.That(endTxnEndpoint).IsEqualTo(kafka.ProducerBootstrapServers);

            await Assert.That(abortTask.IsCompleted).IsFalse();
            await Assert.That(visibilityTask.IsCompleted).IsFalse();

            await kafka.HealCoordinatorAsync(cancellationToken);
            await abortTask.WaitAsync(cancellationToken);

            await using (ITransaction<string, string> recoveryTransaction = producer.BeginTransaction())
            {
                _ = await recoveryTransaction.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = "recovery-key",
                    Value = "recovery-value",
                }, cancellationToken);
                await recoveryTransaction.CommitAsync(cancellationToken);
            }

            ConsumeResult<string, string>? visible = await visibilityTask.WaitAsync(cancellationToken);
            await Assert.That(visible).IsNotNull();
            await Assert.That(visible!.Value.Key).IsEqualTo("recovery-key");
            await Assert.That(visible.Value.Value).IsEqualTo("recovery-value");
        }
        catch (Exception ex)
        {
            testFailure = ex;
        }

        var cleanup = new CleanupFailureCollector();
        await cleanup.CaptureTaskAsync("coordinator healing", () => kafka.HealCoordinatorAsync());
        cleanup.Capture("background task cancellation", backgroundCancellation.Cancel);

        if (abortTask is not null)
        {
            await cleanup.CaptureTaskAsync(
                "abort task observation",
                () => ObserveBackgroundTaskAsync(abortTask, backgroundCancellation.Token));
        }

        if (visibilityTask is not null)
        {
            await cleanup.CaptureTaskAsync(
                "visibility task observation",
                () => ObserveBackgroundTaskAsync(visibilityTask, backgroundCancellation.Token));
        }

        await cleanup.CaptureValueTaskAsync("transaction disposal", transaction.DisposeAsync);

        if (testFailure is not null)
        {
            cleanup.WriteFailuresToConsole();
            ExceptionDispatchInfo.Capture(testFailure).Throw();
        }

        cleanup.ThrowIfAny();
    }

    private static async Task ObserveBackgroundTaskAsync(Task task, CancellationToken cleanupCancellation)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cleanupCancellation.IsCancellationRequested)
        {
            // Expected when cleanup cancels an incomplete background operation.
        }
    }

    private async Task WarmTransactionCoordinatorAsync(CancellationToken cancellationToken)
    {
        await using IKafkaProducer<string, string> warmupProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.ProducerBootstrapServers)
            .WithTransactionalId($"transaction-warmup-{Guid.NewGuid():N}")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await warmupProducer.InitTransactionsAsync(cancellationToken);
    }

    private sealed class EndTxnRequestObserver
    {
        private readonly TaskCompletionSource<string> _endTxnSeen =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _sync = new();
        private int? _endTxnCorrelationId;
        private string? _endTxnEndpoint;

        public Task<string> WaitForEndTxnAsync(CancellationToken cancellationToken)
        {
            return _endTxnSeen.Task.WaitAsync(cancellationToken);
        }

        public void Observe(CapturedLogEntry entry)
        {
            if (entry.CategoryName != typeof(KafkaConnection).FullName
                || entry.LogLevel != LogLevel.Debug
                || !entry.TryGetProperty<int>("CorrelationId", out int correlationId))
            {
                return;
            }

            lock (_sync)
            {
                if (entry.EventId.Id == KafkaConnection.SendingRequestEventId
                    && entry.TryGetProperty<ApiKey>("ApiKey", out ApiKey apiKey)
                    && apiKey == ApiKey.EndTxn
                    && entry.TryGetProperty<string>("Host", out string? host)
                    && host is not null
                    && entry.TryGetProperty<int>("Port", out int port))
                {
                    _endTxnCorrelationId = correlationId;
                    _endTxnEndpoint = $"{host}:{port}";
                    return;
                }

                if (_endTxnCorrelationId == correlationId && _endTxnEndpoint is not null
                    && entry.EventId.Id == KafkaConnection.RequestSentWaitingForResponseEventId)
                {
                    _endTxnSeen.TrySetResult(_endTxnEndpoint);
                }
            }
        }
    }
}
