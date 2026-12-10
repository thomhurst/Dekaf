using System.Net.Sockets;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// The pattern-subscription refresh is best-effort and runs on the foreground poll, so a
/// cluster-wide blip must not throw a transport failure out of the consume call.
/// </summary>
public sealed class ConsumerPatternSubscriptionRefreshTests
{
    [Test]
    public async Task FilterRefresh_MetadataUnreachableOnce_PollSurvivesAndRetriesAfterBackoff()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateMetadataConnection("orders-eu", "orders-us", "payments");
        int attempts = 0;
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref attempts) == 1
                ? throw new SocketException((int)SocketError.ConnectionRefused)
                : new ValueTask<IKafkaConnection>(connection));

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        Func<string, bool> filter = static topic => topic.StartsWith("orders-", StringComparison.Ordinal);
        consumer.Subscribe(filter);

        // No broker reachable: the refresh reports no change instead of throwing.
        await Assert.That(await InvokeRefreshFilteredTopicsAsync(consumer, filter)).IsFalse();
        await Assert.That(consumer.Subscription.Count).IsEqualTo(0);

        // Without an established subscription the next attempt is due after the retry backoff
        // (1 ms here), not after the 30 s refresh interval.
        while (!await InvokeRefreshFilteredTopicsAsync(consumer, filter))
        {
            await Task.Yield();
        }

        await Assert.That(consumer.Subscription).Contains("orders-eu");
        await Assert.That(consumer.Subscription).Contains("orders-us");
        await Assert.That(consumer.Subscription).DoesNotContain("payments");
    }

    [Test]
    public async Task RoutineMetadataRefresh_TracksSubscriptionAndManualAssignmentChanges()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateMetadataConnection();
        pool.GetConnectionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));
        await using MetadataManager metadata = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadata);

        await AssertRequestedTopicsAsync([]);
        consumer.Subscribe("orders", "payments");
        await AssertRequestedTopicsAsync(["orders", "payments"]);
        consumer.Subscribe(static topic => topic.StartsWith("orders", StringComparison.Ordinal));
        await AssertRequestedTopicsAsync(null);
        consumer.Subscribe("shipments");
        await AssertRequestedTopicsAsync(["shipments"]);
        consumer.Assign(new TopicPartition("sales", 0), new TopicPartition("sales", 1));
        await AssertRequestedTopicsAsync(["sales"]);
        consumer.IncrementalAssign([new TopicPartitionOffset("invoices", 0, 10)]);
        await AssertRequestedTopicsAsync(["sales", "invoices"]);
        consumer.IncrementalUnassign([new TopicPartition("sales", 0)]);
        await AssertRequestedTopicsAsync(["sales", "invoices"]);
        consumer.IncrementalUnassign([new TopicPartition("sales", 1)]);
        await AssertRequestedTopicsAsync(["invoices"]);
        consumer.Unassign();
        await AssertRequestedTopicsAsync([]);
        consumer.Subscribe("orders");
        consumer.Unsubscribe();
        await AssertRequestedTopicsAsync([]);

        async Task AssertRequestedTopicsAsync(string[]? expected)
        {
            connection.ClearReceivedCalls();
            await metadata.RefreshMetadataAsync();
            MetadataRequest request = connection.ReceivedCalls()
                .SelectMany(static call => call.GetArguments()).OfType<MetadataRequest>().Single();
            if (expected is null)
            {
                await Assert.That(request.Topics).IsNull();
                return;
            }

            await Assert.That(request.Topics).IsNotNull();
            await Assert.That(request.Topics!.Select(static topic => topic.Name!)).IsEquivalentTo(expected);
        }
    }

    [Test]
    public async Task FilterRefresh_AuthenticationFailure_Propagates()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Throws(new AuthenticationException("SASL authentication failed"));

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        Func<string, bool> filter = static _ => true;
        consumer.Subscribe(filter);

        await Assert.That(async () => await InvokeRefreshFilteredTopicsAsync(consumer, filter))
            .Throws<AuthenticationException>();

        // The refresh stays due: when the prefetch loop hit the failure, the next foreground poll
        // retries the refresh and throws it to the caller instead of waiting 30 s.
        await Assert.That(async () => await InvokeRefreshFilteredTopicsAsync(consumer, filter))
            .Throws<AuthenticationException>();
    }

    [Test]
    public async Task FilterRefresh_FilterCallbackFatalFailure_StaysDue()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateMetadataConnection("orders-eu");
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        int calls = 0;
        Func<string, bool> filter = _ =>
        {
            Interlocked.Increment(ref calls);
            throw new AuthorizationException("Topic authorization failed");
        };
        consumer.Subscribe(filter);

        await Assert.That(async () => await InvokeRefreshFilteredTopicsAsync(consumer, filter))
            .Throws<AuthorizationException>();

        // The subscription is still empty, so the consumer has no assignment. The refresh stays due,
        // and the next foreground poll calls the filter again and throws instead of waiting 30 s.
        await Assert.That(consumer.Subscription.Count).IsEqualTo(0);
        await Assert.That(async () => await InvokeRefreshFilteredTopicsAsync(consumer, filter))
            .Throws<AuthorizationException>();
        await Assert.That(Volatile.Read(ref calls)).IsEqualTo(2);
    }

    [Test]
    public async Task FilterRefresh_FailureRacingCallerCancellation_SurfacesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns<ValueTask<IKafkaConnection>>(_ =>
            {
                // The socket reports its failure after the caller already cancelled.
                cancellation.Cancel();
                throw new SocketException((int)SocketError.ConnectionReset);
            });

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        Func<string, bool> filter = static _ => true;
        consumer.Subscribe(filter);

        await Assert.That(async () => await InvokeRefreshFilteredTopicsAsync(consumer, filter, cancellation.Token))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task ConsumeOneAsync_PrefetchStoppedByFatalFailure_NoAssignment_Throws()
    {
        (KafkaConsumer<string, string> consumer, MetadataManager metadataManager) =
            await CreateConsumerWithFailedPrefetchAndNoAssignment();
        await using MetadataManager metadata = metadataManager;
        await using KafkaConsumer<string, string> disposeConsumer = consumer;

        // The filter matches no topic, so nothing is assigned and the prefetch buffer is never read.
        // The failure that stopped prefetching still reaches the caller instead of a timeout.
        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), CancellationToken.None))
            .Throws<AuthorizationException>();
    }

    [Test]
    public async Task ConsumeAsync_PrefetchStoppedByFatalFailure_NoAssignment_Throws()
    {
        (KafkaConsumer<string, string> consumer, MetadataManager metadataManager) =
            await CreateConsumerWithFailedPrefetchAndNoAssignment();
        await using MetadataManager metadata = metadataManager;
        await using KafkaConsumer<string, string> disposeConsumer = consumer;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await Assert.That(async () =>
            {
                await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(timeout.Token))
                {
                }
            })
            .Throws<AuthorizationException>();
    }

    private static async Task<(KafkaConsumer<string, string> Consumer, MetadataManager MetadataManager)> CreateConsumerWithFailedPrefetchAndNoAssignment()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateMetadataConnection("orders-eu");
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));

        MetadataManager metadataManager = CreateMetadataManager(pool);
        KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        Func<string, bool> filter = static _ => false;
        consumer.Subscribe(filter);
        await Assert.That(await InvokeRefreshFilteredTopicsAsync(consumer, filter)).IsFalse();

        typeof(KafkaConsumer<string, string>)
            .GetField("_initialized", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(consumer, true);

        // As the prefetch loop does when a fatal failure (here a topic filter that threw once) stops it.
        MpscFetchBuffer buffer = (MpscFetchBuffer)(typeof(KafkaConsumer<string, string>)
            .GetField("_prefetchBuffer", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_prefetchBuffer field not found")).GetValue(consumer)!;
        KafkaConsumer<string, string>.CompletePrefetchBuffer(
            buffer,
            new AuthorizationException("Topic authorization failed"));
        return (consumer, metadataManager);
    }

    private static IKafkaConnection CreateMetadataConnection(params string[] topics)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<MetadataResponse>(new MetadataResponse
            {
                ClusterId = "test-cluster",
                ControllerId = 1,
                Brokers = [new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9093 }],
                Topics =
                [
                    .. topics.Select(static topic => new TopicMetadata
                    {
                        ErrorCode = ErrorCode.None,
                        Name = topic,
                        Partitions =
                        [
                            new PartitionMetadata
                            {
                                ErrorCode = ErrorCode.None,
                                PartitionIndex = 0,
                                LeaderId = 1,
                                LeaderEpoch = 0,
                                ReplicaNodes = [1],
                                IsrNodes = [1]
                            }
                        ]
                    })
                ]
            }));
        return connection;
    }

    private static MetadataManager CreateMetadataManager(IConnectionPool pool)
    {
        var metadataManager = new MetadataManager(pool, ["localhost:9092"]);
        FieldInfo field = typeof(MetadataManager)
            .GetField("_metadataApiVersion", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_metadataApiVersion field not found");
        field.SetValue(metadataManager, MetadataRequest.HighestSupportedVersion);
        return metadataManager;
    }

    private static KafkaConsumer<string, string> CreateConsumer(IConnectionPool pool, MetadataManager metadataManager)
    {
        return new(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "test-consumer",
                GroupId = "test-group",
                RetryBackoffMs = 1,
                RetryBackoffMaxMs = 1
            },
            Serializers.String,
            Serializers.String,
            pool,
            metadataManager);
    }

    private static async ValueTask<bool> InvokeRefreshFilteredTopicsAsync(
        KafkaConsumer<string, string> consumer,
        Func<string, bool> filter,
        CancellationToken cancellationToken = default)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>)
            .GetMethod("RefreshFilteredTopicsAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("RefreshFilteredTopicsAsync method not found");

        try
        {
            return await ((ValueTask<bool>)method.Invoke(consumer, [filter, cancellationToken])!).ConfigureAwait(false);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}
