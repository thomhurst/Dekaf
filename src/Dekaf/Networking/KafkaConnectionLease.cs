namespace Dekaf.Networking;

internal readonly struct KafkaConnectionLease(
    IKafkaConnection connection,
    IRetirableKafkaConnection? retirableConnection) : IDisposable
{
    public IKafkaConnection Connection
    {
        get;
    } = connection;

    public void Dispose()
    {
        retirableConnection?.ReleaseLease();
    }

    internal static bool TryAcquire(IKafkaConnection connection, out KafkaConnectionLease lease)
    {
        if (connection is IRetirableKafkaConnection retirableConnection)
        {
            if (!retirableConnection.TryAcquireLease())
            {
                lease = default;
                return false;
            }

            lease = new KafkaConnectionLease(connection, retirableConnection);
            return true;
        }

        lease = new KafkaConnectionLease(connection, null);
        return true;
    }
}

internal static class ConnectionPoolLeaseExtensions
{
    private static readonly TimeSpan s_leaseRetryDelay = TimeSpan.FromMilliseconds(1);

    // Each overload returns the lease synchronously when the pool hands back a completed
    // connection whose lease is free. A pending acquisition or a refused lease (the
    // connection is retiring) continues on the asynchronous retry loop.
    public static ValueTask<KafkaConnectionLease> LeaseConnectionAsync(
        this IConnectionPool connectionPool,
        int brokerId,
        CancellationToken cancellationToken)
    {
        ValueTask<IKafkaConnection> acquisition = connectionPool.GetConnectionAsync(brokerId, cancellationToken);
        if (acquisition.IsCompletedSuccessfully)
        {
            IKafkaConnection connection = acquisition.Result;
            if (KafkaConnectionLease.TryAcquire(connection, out KafkaConnectionLease lease))
            {
                return new ValueTask<KafkaConnectionLease>(lease);
            }

            acquisition = new ValueTask<IKafkaConnection>(connection);
        }

        return LeaseConnectionSlowAsync(connectionPool, brokerId, acquisition, cancellationToken);
    }

    public static ValueTask<KafkaConnectionLease> LeaseConnectionAsync(
        this IConnectionPool connectionPool,
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        ValueTask<IKafkaConnection> acquisition = connectionPool.GetConnectionAsync(host, port, cancellationToken);
        if (acquisition.IsCompletedSuccessfully)
        {
            IKafkaConnection connection = acquisition.Result;
            if (KafkaConnectionLease.TryAcquire(connection, out KafkaConnectionLease lease))
            {
                return new ValueTask<KafkaConnectionLease>(lease);
            }

            acquisition = new ValueTask<IKafkaConnection>(connection);
        }

        return LeaseConnectionSlowAsync(connectionPool, host, port, acquisition, cancellationToken);
    }

    public static ValueTask<KafkaConnectionLease> LeaseConnectionByIndexAsync(
        this IConnectionPool connectionPool,
        int brokerId,
        int index,
        CancellationToken cancellationToken)
    {
        ValueTask<IKafkaConnection> acquisition = connectionPool.GetConnectionByIndexAsync(brokerId, index, cancellationToken);
        if (acquisition.IsCompletedSuccessfully)
        {
            IKafkaConnection connection = acquisition.Result;
            if (KafkaConnectionLease.TryAcquire(connection, out KafkaConnectionLease lease))
            {
                return new ValueTask<KafkaConnectionLease>(lease);
            }

            acquisition = new ValueTask<IKafkaConnection>(connection);
        }

        return LeaseConnectionByIndexSlowAsync(connectionPool, brokerId, index, acquisition, cancellationToken);
    }

    private static async ValueTask<KafkaConnectionLease> LeaseConnectionSlowAsync(
        IConnectionPool connectionPool,
        int brokerId,
        ValueTask<IKafkaConnection> acquisition,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            IKafkaConnection connection = await acquisition.ConfigureAwait(false);
            if (KafkaConnectionLease.TryAcquire(connection, out KafkaConnectionLease lease))
            {
                return lease;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(s_leaseRetryDelay, cancellationToken).ConfigureAwait(false);
            acquisition = connectionPool.GetConnectionAsync(brokerId, cancellationToken);
        }
    }

    private static async ValueTask<KafkaConnectionLease> LeaseConnectionSlowAsync(
        IConnectionPool connectionPool,
        string host,
        int port,
        ValueTask<IKafkaConnection> acquisition,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            IKafkaConnection connection = await acquisition.ConfigureAwait(false);
            if (KafkaConnectionLease.TryAcquire(connection, out KafkaConnectionLease lease))
            {
                return lease;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(s_leaseRetryDelay, cancellationToken).ConfigureAwait(false);
            acquisition = connectionPool.GetConnectionAsync(host, port, cancellationToken);
        }
    }

    private static async ValueTask<KafkaConnectionLease> LeaseConnectionByIndexSlowAsync(
        IConnectionPool connectionPool,
        int brokerId,
        int index,
        ValueTask<IKafkaConnection> acquisition,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            IKafkaConnection connection = await acquisition.ConfigureAwait(false);
            if (KafkaConnectionLease.TryAcquire(connection, out KafkaConnectionLease lease))
            {
                return lease;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(s_leaseRetryDelay, cancellationToken).ConfigureAwait(false);
            acquisition = connectionPool.GetConnectionByIndexAsync(brokerId, index, cancellationToken);
        }
    }
}
