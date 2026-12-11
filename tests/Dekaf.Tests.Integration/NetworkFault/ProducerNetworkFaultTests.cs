using System.Diagnostics;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Integration.NetworkFault;

/// <summary>
/// Producer behaviour under TCP-level faults a killed broker never produces: a connection reset
/// with requests in flight, a connection cut in the middle of a response frame, and a black hole
/// that accepts connections but passes no data. Faults go through the producer proxy only; the
/// verifying consumer reads through the separate consumer proxy.
/// </summary>
[ClassDataSource<TransactionFaultKafkaContainer>(Shared = SharedType.PerTestSession)]
[Category("NetworkPartition")]
[NotInParallel("TransactionFaultKafkaContainer")]
public sealed class ProducerNetworkFaultTests(TransactionFaultKafkaContainer kafka)
{
    private const int MessagesPerWave = 20;
    private static readonly TimeSpan s_testTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan s_faultDuration = TimeSpan.FromSeconds(2);

    [Test]
    public async Task ProduceAsync_ConnectionResetWithRequestsInFlight_DeliversEveryRecordOnceInOrder()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;

        await ProduceThroughFaultAsync(
            ct => kafka.AddResetPeerAsync(ToxiproxyLane.Producer, ct),
            cancellationToken);
    }

    [Test]
    public async Task ProduceAsync_ConnectionCutMidResponse_DeliversEveryRecordOnceInOrder()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;

        // Ten bytes is less than any response frame, so the broker appends the batch and the
        // connection dies with the acknowledgement half read: the retry carries the same
        // sequence and must be deduplicated, not appended again.
        await ProduceThroughFaultAsync(
            ct => kafka.AddLimitDataAsync(ToxiproxyLane.Producer, bytes: 10, ct),
            cancellationToken);
    }

    [Test]
    public async Task ProduceAsync_SharedClientResponsesBlackHoled_ShorterProducerRequestTimeoutOpensNewConnection()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        using var handshakes = new ConnectionHandshakeObserver();
        using Microsoft.Extensions.Logging.ILoggerFactory loggerFactory = handshakes.CreateLoggerFactory();
        var clientRequestTimeout = TimeSpan.FromSeconds(60);

        await using KafkaClient client = Kafka.Connect(kafka.ProducerBootstrapServers, builder => builder
            .WithRequestTimeout(clientRequestTimeout)
            .WithLoggerFactory(loggerFactory));
        await using IKafkaProducer<string, string> producer = await client.CreateProducer<string, string>()
            .WithAcks(Acks.All)
            .WithIdempotence(true)
            .WithRequestTimeout(TimeSpan.FromSeconds(3))
            .WithDeliveryTimeout(TimeSpan.FromSeconds(90))
            .BuildAsync(cancellationToken);

        int next = 0;
        await ProduceWaveAsync(producer, topic, ref next, cancellationToken);

        Task faultedWave;
        try
        {
            int handshakesBeforeFault = handshakes.Handshakes;

            // Downstream: the connection stays open and the broker appends the records, but no
            // response comes back. Only the producer's own request timeout can notice, and
            // with one partition nothing else wakes its send loop.
            await kafka.AddTimeoutAsync(ToxiproxyLane.Producer, cancellationToken);
            faultedWave = ProduceWaveAsync(producer, topic, ref next, cancellationToken);

            // The shared connection's own timeout is the client's 60 seconds, and every retry
            // on that connection would push it further out. A handshake well inside it means
            // the producer's timeout took the connection out of the pool.
            await handshakes.WaitForHandshakeAfterAsync(handshakesBeforeFault, cancellationToken)
                .WaitAsync(clientRequestTimeout / 2, cancellationToken);
        }
        finally
        {
            await kafka.HealNetworkFaultsAsync(CancellationToken.None);
        }

        await faultedWave;
        await ProduceWaveAsync(producer, topic, ref next, cancellationToken);

        string[] expected = Enumerable.Range(0, next).Select(static i => $"value-{i}").ToArray();
        List<string> consumed = await ReadCommittedAsync(topic, expected.Length, cancellationToken);

        // The appended-but-unacknowledged wave is retried on the new connection and deduplicated.
        await Assert.That(string.Join(',', consumed)).IsEqualTo(string.Join(',', expected));
    }

    [Test]
    public async Task ProduceAsync_BrokerUnreachableAfterConnecting_DeliveryTimeoutCarriesTheTransportFailure()
    {
        // The broker becomes unreachable after the producer has connected: the delivery timeout
        // must carry the connection failure, so a caller can tell an unreachable cluster from a
        // slow one without reading logs (#4800).
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.ProducerBootstrapServers)
            .WithRequestTimeout(TimeSpan.FromSeconds(2))
            .WithDeliveryTimeout(TimeSpan.FromSeconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(topic, "key", "before", cancellationToken);

        try
        {
            await kafka.DisableLaneAsync(ToxiproxyLane.Producer, cancellationToken);

            KafkaTimeoutException? timeout = await Assert.ThrowsAsync<KafkaTimeoutException>(async () =>
                await producer.ProduceAsync(topic, "key", "during", cancellationToken));

            await Assert.That(timeout!.TimeoutKind).IsEqualTo(TimeoutKind.Delivery);
            await Assert.That(timeout.InnerException).IsNotNull();
            await Assert.That(timeout.Message).Contains("No usable connection to broker");
        }
        finally
        {
            await kafka.HealNetworkFaultsAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task ProduceAsync_ResponsesBlackHoled_ResponseTimeoutRetriesBeforeRequestTimeout()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        using var handshakes = new ConnectionHandshakeObserver();
        using Microsoft.Extensions.Logging.ILoggerFactory loggerFactory = handshakes.CreateLoggerFactory();
        var requestTimeout = TimeSpan.FromSeconds(60);

        // The broker keeps a 60-second replication timeout while the producer stops waiting on a
        // silent connection after 3 seconds. Before the response timeout existed, a delivery
        // timeout shorter than the request timeout failed the build.
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.ProducerBootstrapServers)
            .WithAcks(Acks.All)
            .WithIdempotence(true)
            .WithRequestTimeout(requestTimeout)
            .WithResponseTimeout(TimeSpan.FromSeconds(3))
            .WithDeliveryTimeout(TimeSpan.FromSeconds(30))
            .WithLoggerFactory(loggerFactory)
            .BuildAsync(cancellationToken);

        int next = 0;
        await ProduceWaveAsync(producer, topic, ref next, cancellationToken);

        Task faultedWave;
        try
        {
            int handshakesBeforeFault = handshakes.Handshakes;

            // Downstream: the broker appends the records, but no response comes back.
            await kafka.AddTimeoutAsync(ToxiproxyLane.Producer, cancellationToken);
            faultedWave = ProduceWaveAsync(producer, topic, ref next, cancellationToken);

            // Both the send loop and the connection would otherwise wait the full request timeout.
            await handshakes.WaitForHandshakeAfterAsync(handshakesBeforeFault, cancellationToken)
                .WaitAsync(requestTimeout / 2, cancellationToken);
        }
        finally
        {
            await kafka.HealNetworkFaultsAsync(CancellationToken.None);
        }

        await faultedWave;
        await ProduceWaveAsync(producer, topic, ref next, cancellationToken);

        string[] expected = Enumerable.Range(0, next).Select(static i => $"value-{i}").ToArray();
        List<string> consumed = await ReadCommittedAsync(topic, expected.Length, cancellationToken);

        await Assert.That(string.Join(',', consumed)).IsEqualTo(string.Join(',', expected));
    }

    [Test]
    public async Task InitTransactionsAsync_BlackHoledCoordinator_TimesOutWithinMaxBlockAndRecovers()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        string transactionalId = $"network-fault-init-{Guid.NewGuid():N}";
        var maxBlock = TimeSpan.FromSeconds(3);
        await WarmTransactionCoordinatorAsync(transactionalId, cancellationToken);

        await using IKafkaProducer<string, string> producer = await CreateTransactionalProducerAsync(
            transactionalId, maxBlock, cancellationToken);

        try
        {
            // Upstream: the requests never reach the broker, so nothing is left half applied.
            await kafka.AddTimeoutAsync(
                ToxiproxyLane.Producer, cancellationToken, direction: ToxiproxyDirection.Upstream);
            var stopwatch = Stopwatch.StartNew();

            KafkaTimeoutException? exception = await Assert.That(() => producer.InitTransactionsAsync(cancellationToken).AsTask())
                .Throws<KafkaTimeoutException>();

            await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
            await Assert.That(stopwatch.Elapsed).IsLessThan(maxBlock + TimeSpan.FromSeconds(3));
        }
        finally
        {
            await kafka.HealNetworkFaultsAsync(CancellationToken.None);
        }

        await producer.InitTransactionsAsync(cancellationToken);
        await using (ITransaction<string, string> transaction = producer.BeginTransaction())
        {
            _ = await transaction.ProduceAsync(topic, "recovered-key", "recovered-value", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        List<string> visible = await ReadCommittedAsync(topic, expectedCount: 1, cancellationToken);
        await Assert.That(string.Join(',', visible)).IsEqualTo("recovered-value");
    }

    [Test]
    public async Task CommitAsync_BlackHoledCoordinator_TimesOutWithinMaxBlock_AndTheTransactionStaysAtomic()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        string transactionalId = $"network-fault-commit-{Guid.NewGuid():N}";
        var maxBlock = TimeSpan.FromSeconds(3);
        string[] firstTransaction = ["first-0", "first-1", "first-2"];
        string[] secondTransaction = ["second-0", "second-1", "second-2"];
        await WarmTransactionCoordinatorAsync(transactionalId, cancellationToken);

        await using (IKafkaProducer<string, string> producer = await CreateTransactionalProducerAsync(transactionalId, maxBlock, cancellationToken))
        {
            await producer.InitTransactionsAsync(cancellationToken);
            await using ITransaction<string, string> transaction = producer.BeginTransaction();
            foreach (string value in firstTransaction)
            {
                _ = await transaction.ProduceAsync(topic, "key", value, cancellationToken);
            }

            try
            {
                // Downstream: EndTxn reaches the coordinator but its answer never comes back, so
                // the client cannot know whether the transaction committed.
                await kafka.AddTimeoutAsync(ToxiproxyLane.Producer, cancellationToken);
                var stopwatch = Stopwatch.StartNew();

                KafkaTimeoutException? exception = await Assert.That(() => transaction.CommitAsync(cancellationToken).AsTask())
                    .Throws<KafkaTimeoutException>();

                await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
                await Assert.That(stopwatch.Elapsed).IsLessThan(maxBlock + TimeSpan.FromSeconds(3));
            }
            finally
            {
                await kafka.HealNetworkFaultsAsync(CancellationToken.None);
            }

            // An EndTxn that was written and never answered has an unknown outcome. The producer
            // must not start another transaction on top of it.
            await Assert.That(() => producer.BeginTransaction()).Throws<FatalTransactionException>();
        }

        // Recovery is a new producer with the same transactional id: InitTransactions fences the
        // old one and settles the pending transaction one way or the other.
        await using (IKafkaProducer<string, string> successor = await CreateTransactionalProducerAsync(
            transactionalId, TimeSpan.FromSeconds(60), cancellationToken))
        {
            await successor.InitTransactionsAsync(cancellationToken);
            await using ITransaction<string, string> transaction = successor.BeginTransaction();
            foreach (string value in secondTransaction)
            {
                _ = await transaction.ProduceAsync(topic, "key", value, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        // The second transaction is the fence: once its records are visible, the first one is
        // settled. It is visible whole and once, or not at all; never in part and never twice.
        List<string> visible = await ReadCommittedUntilAsync(topic, secondTransaction[^1], cancellationToken);
        string[] visibleFirst = visible.Where(value => value.StartsWith("first-", StringComparison.Ordinal)).ToArray();
        string[] visibleSecond = visible.Where(value => value.StartsWith("second-", StringComparison.Ordinal)).ToArray();

        await Assert.That(string.Join(',', visibleSecond)).IsEqualTo(string.Join(',', secondTransaction));
        if (visibleFirst.Length != 0)
        {
            await Assert.That(string.Join(',', visibleFirst)).IsEqualTo(string.Join(',', firstTransaction));
        }

        await Assert.That(visible.Count).IsEqualTo(visibleFirst.Length + visibleSecond.Length);
    }

    private async Task ProduceThroughFaultAsync(
        Func<CancellationToken, Task> injectFaultAsync,
        CancellationToken cancellationToken)
    {
        string topic = await kafka.CreateTestTopicAsync();
        using var handshakes = new ConnectionHandshakeObserver();
        using Microsoft.Extensions.Logging.ILoggerFactory loggerFactory = handshakes.CreateLoggerFactory();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.ProducerBootstrapServers)
            .WithAcks(Acks.All)
            .WithIdempotence(true)
            .WithDeliveryTimeout(TimeSpan.FromSeconds(90))
            .WithLoggerFactory(loggerFactory)
            .BuildAsync(cancellationToken);

        int next = 0;
        await ProduceWaveAsync(producer, topic, ref next, cancellationToken);

        Task faultedWave;
        try
        {
            int handshakesBeforeFault = handshakes.Handshakes;
            await injectFaultAsync(cancellationToken);

            // Started while the fault is active: these requests meet it on the wire.
            faultedWave = ProduceWaveAsync(producer, topic, ref next, cancellationToken);

            // A handshake after the injection means the fault cut the connection and the client
            // is reconnecting into it, so the test cannot pass on a fault that never bit.
            await handshakes.WaitForHandshakeAfterAsync(handshakesBeforeFault, cancellationToken);
            await Task.Delay(s_faultDuration, cancellationToken);
        }
        finally
        {
            await kafka.HealNetworkFaultsAsync(CancellationToken.None);
        }

        // The same producer instance recovers: the wave caught by the fault completes, and so
        // does one sent after the heal.
        await faultedWave;
        await ProduceWaveAsync(producer, topic, ref next, cancellationToken);

        string[] expected = Enumerable.Range(0, next).Select(static i => $"value-{i}").ToArray();
        List<string> consumed = await ReadCommittedAsync(topic, expected.Length, cancellationToken);

        // Exactly the produced sequence: a lost record, a duplicate or a reorder all break it.
        await Assert.That(string.Join(',', consumed)).IsEqualTo(string.Join(',', expected));
    }

    private static Task ProduceWaveAsync(
        IKafkaProducer<string, string> producer,
        string topic,
        ref int next,
        CancellationToken cancellationToken)
    {
        // Issued back to back without awaiting, so several requests are in flight at once and the
        // single partition's append order is the call order.
        var sends = new Task[MessagesPerWave];
        for (int i = 0; i < sends.Length; i++)
        {
            sends[i] = producer.ProduceAsync(topic, "key", $"value-{next}", cancellationToken).AsTask();
            next++;
        }

        return Task.WhenAll(sends);
    }

    /// <summary>
    /// Initializes <paramref name="transactionalId"/> once with the default max.block.ms, before
    /// the test's own producer runs on a few seconds. The first transactional request after the
    /// container starts can wait for <c>__transaction_state</c> to be created and its partition to
    /// load, and until then the coordinator answers NOT_COORDINATOR or COORDINATOR_LOAD_IN_PROGRESS;
    /// that wait must not spend the budget the test measures. The test's producer fences this one.
    /// </summary>
    private async Task WarmTransactionCoordinatorAsync(string transactionalId, CancellationToken cancellationToken)
    {
        await using IKafkaProducer<string, string> warmupProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.ProducerBootstrapServers)
            .WithTransactionalId(transactionalId)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await warmupProducer.InitTransactionsAsync(cancellationToken);
    }

    private async Task<IKafkaProducer<string, string>> CreateTransactionalProducerAsync(
        string transactionalId,
        TimeSpan maxBlock,
        CancellationToken cancellationToken)
    {
        return await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.ProducerBootstrapServers)
            .WithTransactionalId(transactionalId)
            .WithMaxBlock(maxBlock)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
    }

    private Task<List<string>> ReadCommittedAsync(
        string topic,
        int expectedCount,
        CancellationToken cancellationToken)
    {
        return ReadCommittedCoreAsync(topic, values => values.Count >= expectedCount, cancellationToken);
    }

    private Task<List<string>> ReadCommittedUntilAsync(
        string topic,
        string lastExpectedValue,
        CancellationToken cancellationToken)
    {
        return ReadCommittedCoreAsync(
            topic,
            values => values.Count > 0 && values[^1] == lastExpectedValue,
            cancellationToken);
    }

    private async Task<List<string>> ReadCommittedCoreAsync(
        string topic,
        Func<List<string>, bool> isComplete,
        CancellationToken cancellationToken)
    {
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId($"network-fault-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        var values = new List<string>();
        while (!isComplete(values))
        {
            ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(60), cancellationToken);
            if (result is null)
            {
                break;
            }

            values.Add(result.Value.Value);
        }

        // One more poll: a duplicate appended after the expected tail would arrive here.
        ConsumeResult<string, string>? extra = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(3), cancellationToken);
        if (extra is not null)
        {
            values.Add(extra.Value.Value);
        }

        return values;
    }
}
