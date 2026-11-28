using Dekaf.Networking;
using NSubstitute;

namespace Dekaf.Tests.Unit.Networking;

public sealed class KafkaConnectionLeaseTests
{
    [Test]
    public async Task LeaseConnectionByIndex_RetiredSelection_RetriesAndReleasesLease()
    {
        await using var retiredConnection = new KafkaConnection("localhost", 9092);
        await using var activeConnection = new KafkaConnection("localhost", 9093);
        ((IRetirableKafkaConnection)retiredConnection).BeginRetirement();
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        int selectionCount = 0;
        pool.GetConnectionByIndexAsync(1, 2, Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult<IKafkaConnection>(
                Interlocked.Increment(ref selectionCount) == 1
                    ? retiredConnection
                    : activeConnection));

        using (KafkaConnectionLease lease = await pool.LeaseConnectionByIndexAsync(1, 2, CancellationToken.None))
        {
            await Assert.That(lease.Connection).IsSameReferenceAs(activeConnection);
            await Assert.That(((IRetirableKafkaConnection)activeConnection).LeaseCount).IsEqualTo(1);
        }

        _ = pool.Received(2).GetConnectionByIndexAsync(1, 2, Arg.Any<CancellationToken>());
        await Assert.That(((IRetirableKafkaConnection)activeConnection).LeaseCount).IsEqualTo(0);
    }

    [Test]
    public async Task LeaseConnection_NonRetirableConnection_ReturnsNoOpLease()
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(1, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));

        using KafkaConnectionLease lease = await pool.LeaseConnectionAsync(1, CancellationToken.None);

        await Assert.That(lease.Connection).IsSameReferenceAs(connection);
    }

    [Test]
    public async Task LeaseConnectionByEndpoint_RetiredSelection_RetriesAndReleasesLease()
    {
        await using var retiredConnection = new KafkaConnection("localhost", 9092);
        await using var activeConnection = new KafkaConnection("localhost", 9093);
        ((IRetirableKafkaConnection)retiredConnection).BeginRetirement();
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        int selectionCount = 0;
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult<IKafkaConnection>(
                Interlocked.Increment(ref selectionCount) == 1
                    ? retiredConnection
                    : activeConnection));

        using (KafkaConnectionLease lease = await pool.LeaseConnectionAsync("localhost", 9092, CancellationToken.None))
        {
            await Assert.That(lease.Connection).IsSameReferenceAs(activeConnection);
            await Assert.That(((IRetirableKafkaConnection)activeConnection).LeaseCount).IsEqualTo(1);
        }

        _ = pool.Received(2).GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>());
        await Assert.That(((IRetirableKafkaConnection)activeConnection).LeaseCount).IsEqualTo(0);
    }
}
