using Dekaf.Compression;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Unit tests for the BrokerSender per-broker sender thread.
/// Since BrokerSender requires many dependencies for a full integration test,
/// these tests focus on the construction, enqueue, and disposal lifecycle.
/// Full end-to-end behavior is covered by integration tests.
/// </summary>
public sealed class BrokerSenderTests
{
    [Test]
    public async Task GetProduceRequestVersion_CapsOnlyTv1Transactions()
    {
        short implicitVersion = ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion;

        await Assert.That(BrokerSender.GetProduceRequestVersion(
            implicitVersion,
            isTransactional: true,
            usesTransactionV2: false)).IsEqualTo(implicitVersion - 1);
        await Assert.That(BrokerSender.GetProduceRequestVersion(
            implicitVersion,
            isTransactional: true,
            usesTransactionV2: true)).IsEqualTo(implicitVersion);
        await Assert.That(BrokerSender.GetProduceRequestVersion(
            implicitVersion,
            isTransactional: false,
            usesTransactionV2: false)).IsEqualTo(implicitVersion);
        await Assert.That(BrokerSender.GetProduceRequestVersion(
            implicitVersion - 2,
            isTransactional: true,
            usesTransactionV2: false)).IsEqualTo(implicitVersion - 2);
        await Assert.That(BrokerSender.GetProduceRequestVersion(
            ProduceRequest.HighestSupportedVersion,
            isTransactional: true,
            usesTransactionV2: false)).IsEqualTo(implicitVersion - 1);
        await Assert.That(BrokerSender.GetProduceRequestVersion(
            ProduceRequest.HighestSupportedVersion,
            isTransactional: true,
            usesTransactionV2: true)).IsEqualTo(ProduceRequest.HighestSupportedVersion);
    }

    private static ProducerOptions CreateDefaultOptions()
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"],
            MaxInFlightRequestsPerConnection = 5,
            Acks = Acks.All,
            DeliveryTimeoutMs = 5000,
            RetryBackoffMs = 100,
            RetryBackoffMaxMs = 1000
        };
    }

    [Test]
    public async Task Disposal_Graceful_CompletesWithoutError()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        ProducerOptions options = CreateDefaultOptions();
        var accumulator = new RecordAccumulator(options);
        var metadataManager = new MetadataManager(connectionPool, options.BootstrapServers);

        var sender = new BrokerSender(
            brokerId: 1,
            connectionPool,
            metadataManager,
            accumulator,
            options,
            new CompressionCodecRegistry(),
            inflightTracker: new PartitionInflightTracker(),

            getProduceApiVersion: () => -1,
            setProduceApiVersion: _ =>
            {
            },
            isTransactional: () => false,
            tryEnsurePartitionsInTransaction: null,
            bumpEpoch: null,
            getProducerState: null,
            rerouteBatch: null,
            onAcknowledgement: null,
            logger: null);

        // Should dispose gracefully without throwing
        await sender.DisposeAsync();

        // Dispose idempotent
        await sender.DisposeAsync();

        await accumulator.DisposeAsync();
        await metadataManager.DisposeAsync();
    }

    [Test]
    [NotInParallel]
    public async Task Disposal_AfterChannelComplete_NoDeadlock()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        ProducerOptions options = CreateDefaultOptions();
        var accumulator = new RecordAccumulator(options);
        var metadataManager = new MetadataManager(connectionPool, options.BootstrapServers);

        var sender = new BrokerSender(
            brokerId: 1,
            connectionPool,
            metadataManager,
            accumulator,
            options,
            new CompressionCodecRegistry(),
            inflightTracker: new PartitionInflightTracker(),

            getProduceApiVersion: () => -1,
            setProduceApiVersion: _ =>
            {
            },
            isTransactional: () => false,
            tryEnsurePartitionsInTransaction: null,
            bumpEpoch: null,
            getProducerState: null,
            rerouteBatch: null,
            onAcknowledgement: null,
            logger: null);

        // Give the send loop time to start
        await Task.Delay(10);

        // Dispose should complete within timeout
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task disposeTask = sender.DisposeAsync().AsTask();
        await disposeTask.WaitAsync(cts.Token);

        await accumulator.DisposeAsync();
        await metadataManager.DisposeAsync();
    }

    [Test]
    public async Task BrokerSender_ConstructsWithIdempotentTracker()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        ProducerOptions options = CreateDefaultOptions();
        var accumulator = new RecordAccumulator(options);
        var metadataManager = new MetadataManager(connectionPool, options.BootstrapServers);

        var tracker = new PartitionInflightTracker();

        var sender = new BrokerSender(
            brokerId: 1,
            connectionPool,
            metadataManager,
            accumulator,
            options,
            new CompressionCodecRegistry(),
            inflightTracker: tracker,

            getProduceApiVersion: () => 9,
            setProduceApiVersion: _ =>
            {
            },
            isTransactional: () => false,
            tryEnsurePartitionsInTransaction: null,
            bumpEpoch: null,
            getProducerState: null,
            rerouteBatch: null,
            onAcknowledgement: null,
            logger: null);

        await sender.DisposeAsync();
        await accumulator.DisposeAsync();
        await metadataManager.DisposeAsync();
    }

    [Test]
    public async Task BrokerSender_ConstructsWithTransactionalCallbacks()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        ProducerOptions options = CreateDefaultOptions();
        var accumulator = new RecordAccumulator(options);
        var metadataManager = new MetadataManager(connectionPool, options.BootstrapServers);

        bool transactionCalled = false;
        var sender = new BrokerSender(
            brokerId: 1,
            connectionPool,
            metadataManager,
            accumulator,
            options,
            new CompressionCodecRegistry(),
            inflightTracker: new PartitionInflightTracker(),

            getProduceApiVersion: () => 9,
            setProduceApiVersion: _ =>
            {
            },
            isTransactional: () => true,
            tryEnsurePartitionsInTransaction: (_, _, _, _, _) =>
            {
                transactionCalled = true;
                return TransactionPartitionEnrollmentResult.Enrolled;
            },
            bumpEpoch: null,
            getProducerState: null,
            rerouteBatch: null,
            onAcknowledgement: null,
            logger: null);

        await sender.DisposeAsync();
        await accumulator.DisposeAsync();
        await metadataManager.DisposeAsync();

        // Transaction callback should not have been called (no batches enqueued)
        await Assert.That(transactionCalled).IsFalse();
    }
}
