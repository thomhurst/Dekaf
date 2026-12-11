using Dekaf.Networking;
using static Dekaf.Tests.Unit.Networking.ConnectionPoolTests;

namespace Dekaf.Tests.Unit.Networking;

/// <summary>
/// Cached, connected and unthrottled acquisitions complete synchronously; everything else
/// keeps the asynchronous path's behavior.
/// </summary>
public sealed class ConnectionPoolFastPathTests
{
    [Test]
    public async Task GetConnectionAsync_SingleConnectionCached_CompletesSynchronously()
    {
        await using ConnectionPool pool = CreatePool(connectionsPerBroker: 1, out _);
        IKafkaConnection first = await pool.GetConnectionAsync(1);

        ValueTask<IKafkaConnection> acquisition = pool.GetConnectionAsync(1);

        await Assert.That(acquisition.IsCompletedSuccessfully).IsTrue();
        await Assert.That(acquisition.Result).IsSameReferenceAs(first);
    }

    [Test]
    public async Task GetConnectionAsync_GroupCached_CompletesSynchronously()
    {
        await using ConnectionPool pool = CreatePool(connectionsPerBroker: 2, out List<TestIdleConnection> created);
        _ = await pool.GetConnectionAsync(1);

        ValueTask<IKafkaConnection> acquisition = pool.GetConnectionAsync(1);

        await Assert.That(acquisition.IsCompletedSuccessfully).IsTrue();
        await Assert.That(created).Contains((TestIdleConnection)acquisition.Result);
    }

    [Test]
    public async Task GetConnectionAsync_GroupSlotDisconnected_ReplacesSelectedSlot()
    {
        await using ConnectionPool pool = CreatePool(connectionsPerBroker: 2, out List<TestIdleConnection> created);
        _ = await pool.GetConnectionAsync(1);
        TestIdleConnection[] original = [.. created];
        foreach (TestIdleConnection connection in original)
        {
            connection.DisconnectAt(MonotonicClock.GetMilliseconds());
        }

        IKafkaConnection replacement = await pool.GetConnectionAsync(1);

        await Assert.That(replacement.IsConnected).IsTrue();
        await Assert.That(original).DoesNotContain((TestIdleConnection)replacement);
    }

    [Test]
    public async Task GetConnectionByIndexAsync_SingleConnectionCached_CompletesSynchronously()
    {
        await using ConnectionPool pool = CreatePool(connectionsPerBroker: 1, out _);
        IKafkaConnection first = await pool.GetConnectionByIndexAsync(1, 0);

        ValueTask<IKafkaConnection> acquisition = pool.GetConnectionByIndexAsync(1, 0);

        await Assert.That(acquisition.IsCompletedSuccessfully).IsTrue();
        await Assert.That(acquisition.Result).IsSameReferenceAs(first);
    }

    [Test]
    public async Task GetConnectionByIndexAsync_GroupSlotCached_CompletesSynchronously()
    {
        await using ConnectionPool pool = CreatePool(connectionsPerBroker: 2, out _);
        IKafkaConnection first = await pool.GetConnectionByIndexAsync(1, 1);

        ValueTask<IKafkaConnection> acquisition = pool.GetConnectionByIndexAsync(1, 1);

        await Assert.That(acquisition.IsCompletedSuccessfully).IsTrue();
        await Assert.That(acquisition.Result).IsSameReferenceAs(first);
    }

    [Test]
    public async Task GetConnectionByIndexAsync_GroupSlotDisconnected_ReplacesThatSlot()
    {
        await using ConnectionPool pool = CreatePool(connectionsPerBroker: 2, out _);
        var first = (TestIdleConnection)await pool.GetConnectionByIndexAsync(1, 1);
        first.DisconnectAt(MonotonicClock.GetMilliseconds());

        IKafkaConnection replacement = await pool.GetConnectionByIndexAsync(1, 1);

        await Assert.That(replacement).IsNotSameReferenceAs(first);
        await Assert.That(replacement.IsConnected).IsTrue();
        await Assert.That(pool.GetConnectionByIndexAsync(1, 1).Result).IsSameReferenceAs(replacement);
    }

    [Test]
    public async Task GetConnectionByIndexAsync_NegativeIndexWithCachedGroup_FaultsReturnedTask()
    {
        await using ConnectionPool pool = CreatePool(connectionsPerBroker: 2, out _);
        _ = await pool.GetConnectionByIndexAsync(1, 0);

        ValueTask<IKafkaConnection> acquisition = pool.GetConnectionByIndexAsync(1, -1);

        await Assert.That(async () => await acquisition).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task GetConnectionAsync_EndpointCached_CompletesSynchronously()
    {
        await using ConnectionPool pool = CreatePool(connectionsPerBroker: 1, out _);
        IKafkaConnection first = await pool.GetConnectionAsync("broker-a", 9092);

        ValueTask<IKafkaConnection> acquisition = pool.GetConnectionAsync("broker-a", 9092);

        await Assert.That(acquisition.IsCompletedSuccessfully).IsTrue();
        await Assert.That(acquisition.Result).IsSameReferenceAs(first);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task GetConnectionAsync_BrokerThrottled_WaitsInsteadOfCompletingSynchronously(int connectionsPerBroker)
    {
        await using ConnectionPool pool = CreatePool(connectionsPerBroker, out _);
        _ = await pool.GetConnectionAsync(1);
        _ = await pool.GetConnectionByIndexAsync(1, 0);
        pool.GetBrokerThrottleStateForTest(1, "broker-a", 9092).Observe(60_000);
        using var cancellation = new CancellationTokenSource();

        ValueTask<IKafkaConnection> byBroker = pool.GetConnectionAsync(1, cancellation.Token);
        ValueTask<IKafkaConnection> byIndex = pool.GetConnectionByIndexAsync(1, 0, cancellation.Token);

        await Assert.That(byBroker.IsCompleted).IsFalse();
        await Assert.That(byIndex.IsCompleted).IsFalse();
        await cancellation.CancelAsync();
        await Assert.That(async () => await byBroker).Throws<OperationCanceledException>();
        await Assert.That(async () => await byIndex).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task GetConnectionAsync_DisposedPool_FaultsReturnedTask()
    {
        ConnectionPool pool = CreatePool(connectionsPerBroker: 1, out _);
        _ = await pool.GetConnectionAsync(1);
        await pool.DisposeAsync();

        ValueTask<IKafkaConnection> byBroker = pool.GetConnectionAsync(1);
        ValueTask<IKafkaConnection> byIndex = pool.GetConnectionByIndexAsync(1, 0);
        ValueTask<IKafkaConnection> byEndpoint = pool.GetConnectionAsync("broker-a", 9092);

        await Assert.That(async () => await byBroker).Throws<ObjectDisposedException>();
        await Assert.That(async () => await byIndex).Throws<ObjectDisposedException>();
        await Assert.That(async () => await byEndpoint).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task LeaseConnectionAsync_CachedConnection_CompletesSynchronouslyAndHoldsLease()
    {
        await using ConnectionPool pool = CreatePool(connectionsPerBroker: 2, out _);
        _ = await pool.GetConnectionByIndexAsync(1, 0);
        _ = await pool.GetConnectionAsync("broker-a", 9092);

        ValueTask<KafkaConnectionLease> byIndex = pool.LeaseConnectionByIndexAsync(1, 0, CancellationToken.None);
        ValueTask<KafkaConnectionLease> byBroker = pool.LeaseConnectionAsync(1, CancellationToken.None);
        ValueTask<KafkaConnectionLease> byEndpoint = pool.LeaseConnectionAsync("broker-a", 9092, CancellationToken.None);

        await Assert.That(byIndex.IsCompletedSuccessfully).IsTrue();
        await Assert.That(byBroker.IsCompletedSuccessfully).IsTrue();
        await Assert.That(byEndpoint.IsCompletedSuccessfully).IsTrue();
        using KafkaConnectionLease indexLease = byIndex.Result;
        using KafkaConnectionLease brokerLease = byBroker.Result;
        using KafkaConnectionLease endpointLease = byEndpoint.Result;
        await Assert.That(((IRetirableKafkaConnection)endpointLease.Connection).LeaseCount).IsEqualTo(1);
    }

    private static ConnectionPool CreatePool(int connectionsPerBroker, out List<TestIdleConnection> created)
    {
        var connections = new List<TestIdleConnection>();
        created = connections;
        var pool = new ConnectionPool(
            clientId: "fast-path-test",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: connectionsPerBroker,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                var connection = new TestIdleConnection(brokerId, host, port);
                lock (connections)
                {
                    connections.Add(connection);
                }

                return ValueTask.FromResult<IKafkaConnection>(connection);
            });
        pool.RegisterBroker(1, "broker-a", 9092);
        return pool;
    }
}
