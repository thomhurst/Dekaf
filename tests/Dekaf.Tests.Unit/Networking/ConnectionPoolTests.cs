using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Security.Sasl;
using NSubstitute;

namespace Dekaf.Tests.Unit.Networking;

/// <summary>
/// Tests for ConnectionPool, including behavior with disposed connections
/// and proper error handling for various states.
/// </summary>
public sealed class ConnectionPoolTests
{
    private const int IdleThresholdMs = 60000;

    [Test]
    public async Task ConnectionGroupSetupTimeout_LateSetupFailures_AreObserved()
    {
        var lateFailure = new InvalidOperationException("late group setup failure");
        using var probe = new UnobservedTaskExceptionProbe(lateFailure);

        bool unobserved = await probe.RunAndCollectAsync(async () =>
        {
            await using var pool = new ConnectionPool(
                clientId: "test-client",
                connectionOptions: new ConnectionOptions(),
                connectionsPerBroker: 2,
                connectionFactory: (_, _, _, _, _) => throw new NotSupportedException());
            var first = new TaskCompletionSource<IKafkaConnection>();
            var second = new TaskCompletionSource<IKafkaConnection>();
            using var setupRound = new CancellationTokenSource();
            var wait = (ValueTask)typeof(ConnectionPool)
                .GetMethod("WaitForConnectionGroupSetupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(pool, [
                    new[] { first.Task, second.Task },
                    TimeSpan.FromMilliseconds(1),
                    setupRound,
                    1,
                    "broker-a",
                    9092,
                    CancellationToken.None])!;

            await Assert.That(async () => await wait).Throws<KafkaException>()
                .WithMessageContaining("Connection setup timeout");

            // The setups fail only after the group wait has given up on them.
            first.SetException(lateFailure);
            second.SetException(lateFailure);
        });

        await Assert.That(unobserved).IsFalse();
    }

    // A connection reports its own setup deadline as a TimeoutException, and its timer can fire
    // before the pool's while no caller or pool token has been cancelled.
    [Test]
    public async Task GetConnectionAsync_ConnectionReportsSetupDeadline_ThrowsSetupTimeout()
    {
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => throw new TimeoutException("connection setup deadline"));
        pool.RegisterBroker(1, "broker-a", 9092);

        KafkaException? exception = await Assert.That(async () => await pool.GetConnectionAsync(1))
            .Throws<KafkaException>()
            .WithMessageContaining("Connection setup timeout");

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
    }

    // A cancellation that neither the deadline nor the caller raised (a SASL credential provider
    // cancelling its own lookup, for example) is not a broker timeout and reaches the caller as is.
    [Test]
    public async Task GetConnectionAsync_SetupCancelledByOtherSource_PropagatesCancellation()
    {
        var providerCancellation = new OperationCanceledException("credential lookup cancelled");
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => throw providerCancellation);
        pool.RegisterBroker(1, "broker-a", 9092);

        OperationCanceledException? exception = await Assert.That(async () => await pool.GetConnectionAsync(1))
            .Throws<OperationCanceledException>();

        await Assert.That(exception).IsSameReferenceAs(providerCancellation);
    }

    [Test]
    public async Task StatusSnapshot_ReportsPerBrokerConnectionStateAndRequestFreshness()
    {
        var connection = new TestIdleConnection(7, "broker-a", 9092)
        {
            PendingRequestCount = 3,
            LastSuccessfulRequestTimestampMs = MonotonicClock.GetMilliseconds() - 25
        };
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => ValueTask.FromResult<IKafkaConnection>(connection));
        pool.RegisterBroker(7, "broker-a", 9092);

        BrokerConnectionStatus disconnected = ((IConnectionPoolStatusSource)pool).GetBrokerConnectionStatus().Single();
        await Assert.That(disconnected.State).IsEqualTo(BrokerConnectionState.Disconnected);
        await Assert.That(disconnected.ConnectionCount).IsEqualTo(0);

        _ = await pool.GetConnectionAsync(7);
        BrokerConnectionStatus connected = ((IConnectionPoolStatusSource)pool).GetBrokerConnectionStatus().Single();

        await Assert.That(connected.State).IsEqualTo(BrokerConnectionState.Connected);
        await Assert.That(connected.ConnectionCount).IsEqualTo(1);
        await Assert.That(connected.ConnectedConnectionCount).IsEqualTo(1);
        await Assert.That(connected.PendingRequestCount).IsEqualTo(3);
        await Assert.That(connected.LastSuccessfulRequestAtUtc).IsNotNull();
        await Assert.That(connected.LastConnectionStateChangeAtUtc).IsNotNull();
    }

    [Test]
    public async Task StatusSnapshot_ConcurrentReadsRemainSafeDuringConnectionStateChanges()
    {
        var connection = new TestIdleConnection(7, "broker-a", 9092);
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => ValueTask.FromResult<IKafkaConnection>(connection));
        pool.RegisterBroker(7, "broker-a", 9092);
        _ = await pool.GetConnectionAsync(7);

        Task[] readers = Enumerable.Range(0, Environment.ProcessorCount)
            .Select(_ => Task.Run(() =>
            {
                for (int i = 0; i < 1_000; i++)
                {
                    IReadOnlyList<BrokerConnectionStatus> status = ((IConnectionPoolStatusSource)pool).GetBrokerConnectionStatus();
                    if (status.Count != 1 || status[0].BrokerId != 7)
                    {
                        throw new InvalidOperationException("Broker status snapshot was inconsistent.");
                    }
                }
            }))
            .ToArray();
        var writer = Task.Run(() =>
        {
            for (int i = 0; i < 1_000; i++)
            {
                connection.PendingRequestCount = i & 7;
                connection.LastSuccessfulRequestTimestampMs = MonotonicClock.GetMilliseconds();
                pool.RegisterBroker(7, "broker-a", 9092);
            }
        });

        await Task.WhenAll(readers.Append(writer));
    }

    [Test]
    public async Task StatusSnapshot_ReportsConnectionAttemptFailure()
    {
        long statusTimestamp = 100;
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions
            {
                ReconnectBackoff = TimeSpan.FromMilliseconds(1),
                ReconnectBackoffMax = TimeSpan.FromMilliseconds(1)
            },
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) =>
                ValueTask.FromException<IKafkaConnection>(new IOException("connection refused")),
            statusTimestampProvider: () => Volatile.Read(ref statusTimestamp));
        pool.RegisterBroker(7, "broker-a", 9092);
        long stateChangeTimestamp = GetBrokerStateChangeTimestamp(pool, 7);
        Volatile.Write(ref statusTimestamp, 101);

        await Assert.ThrowsAsync<IOException>(async () => await pool.GetConnectionAsync(7));

        BrokerConnectionStatus status = ((IConnectionPoolStatusSource)pool).GetBrokerConnectionStatus().Single();
        await Assert.That(status.State).IsEqualTo(BrokerConnectionState.Disconnected);
        await Assert.That(status.LastErrorAtUtc).IsNotNull();
        await Assert.That(status.LastError).IsEqualTo("connection refused");
        await Assert.That(GetBrokerStateChangeTimestamp(pool, 7)).IsEqualTo(stateChangeTimestamp);
    }

    [Test]
    public async Task StatusSnapshot_PreservesBrokerDisconnectTimeWhenReplacementFails()
    {
        long statusTimestamp = 100;
        int creationAttempt = 0;
        var connection = new TestIdleConnection(7, "broker-a", 9092)
        {
            LastSuccessfulRequestTimestampMs = 99
        };
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions
            {
                ReconnectBackoff = TimeSpan.FromMilliseconds(1),
                ReconnectBackoffMax = TimeSpan.FromMilliseconds(1)
            },
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => Interlocked.Increment(ref creationAttempt) == 1
                ? ValueTask.FromResult<IKafkaConnection>(connection)
                : ValueTask.FromException<IKafkaConnection>(new IOException("replacement refused")),
            statusTimestampProvider: () => Volatile.Read(ref statusTimestamp));
        pool.RegisterBroker(7, "broker-a", 9092);
        _ = await pool.GetConnectionAsync(7);
        connection.DisconnectAt(101);
        Volatile.Write(ref statusTimestamp, 102);

        await Assert.ThrowsAsync<IOException>(async () => await pool.GetConnectionAsync(7));

        BrokerConnectionStatus status = ((IConnectionPoolStatusSource)pool).GetBrokerConnectionStatus().Single();
        await Assert.That(status.State).IsEqualTo(BrokerConnectionState.Disconnected);
        await Assert.That(status.LastSuccessfulRequestAtUtc).IsNotNull();
        await Assert.That(GetBrokerStateChangeTimestamp(pool, 7)).IsEqualTo(101);
        await Assert.That(GetBrokerSuccessfulRequestTimestamp(pool, 7)).IsEqualTo(99);
    }

    [Test]
    public async Task StatusSnapshot_PreservesRequestFreshnessWhenBrokerEndpointChanges()
    {
        var connection = new TestIdleConnection(7, "broker-a", 9092)
        {
            LastSuccessfulRequestTimestampMs = 99
        };
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => ValueTask.FromResult<IKafkaConnection>(connection));
        pool.RegisterBroker(7, "broker-a", 9092);
        _ = await pool.GetConnectionAsync(7);

        pool.RegisterBroker(7, "broker-b", 9093);

        BrokerConnectionStatus status = ((IConnectionPoolStatusSource)pool).GetBrokerConnectionStatus().Single();
        await Assert.That(status.State).IsEqualTo(BrokerConnectionState.Disconnected);
        await Assert.That(status.LastSuccessfulRequestAtUtc).IsNotNull();
        await Assert.That(GetBrokerSuccessfulRequestTimestamp(pool, 7)).IsEqualTo(99);
    }

    [Test]
    public async Task StatusSnapshot_ReportsControllerEndpointConnection()
    {
        var connection = new TestIdleConnection(-1, "controller-a", 19093);
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => ValueTask.FromResult<IKafkaConnection>(connection));
        _ = await pool.GetConnectionAsync("controller-a", 19093);

        BrokerConnectionStatus status = ((IConnectionPoolStatusSource)pool).GetEndpointConnectionStatus(
            [new ConnectionStatusEndpoint(2, "controller-a", 19093)]).Single();

        await Assert.That(status.BrokerId).IsEqualTo(2);
        await Assert.That(status.State).IsEqualTo(BrokerConnectionState.Connected);
        await Assert.That(status.ConnectionCount).IsEqualTo(1);
        await Assert.That(status.ConnectedConnectionCount).IsEqualTo(1);
    }

    [Test]
    public async Task StatusSnapshot_AggregatesControllerEndpointAliases()
    {
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, host, port, _, _) =>
                ValueTask.FromResult<IKafkaConnection>(new TestIdleConnection(-1, host, port)));
        _ = await pool.GetConnectionAsync("controller-alias-a", 29093);
        _ = await pool.GetConnectionAsync("controller-alias-b", 39093);

        BrokerConnectionStatus status = ((IConnectionPoolStatusSource)pool).GetEndpointConnectionStatus(
            [new ConnectionStatusEndpoint(
                2,
                "controller-a",
                19093,
                [
                    new ConnectionStatusEndpointAlias("controller-alias-a", 29093),
                    new ConnectionStatusEndpointAlias("controller-alias-b", 39093),
                    new ConnectionStatusEndpointAlias("controller-alias-a", 29093)
                ])]).Single();

        await Assert.That(status.ConnectionCount).IsEqualTo(2);
        await Assert.That(status.ConnectedConnectionCount).IsEqualTo(2);
    }

    [Test]
    public async Task StatusSnapshot_PreservesControllerDisconnectTimeWhenReplacementFails()
    {
        long statusTimestamp = 100;
        int creationAttempt = 0;
        var connection = new TestIdleConnection(-1, "controller-a", 19093)
        {
            LastSuccessfulRequestTimestampMs = 99
        };
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions
            {
                ReconnectBackoff = TimeSpan.FromMilliseconds(1),
                ReconnectBackoffMax = TimeSpan.FromMilliseconds(1)
            },
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => Interlocked.Increment(ref creationAttempt) == 1
                ? ValueTask.FromResult<IKafkaConnection>(connection)
                : ValueTask.FromException<IKafkaConnection>(new IOException("replacement refused")),
            statusTimestampProvider: () => Volatile.Read(ref statusTimestamp));
        _ = await pool.GetConnectionAsync("controller-a", 19093);
        connection.DisconnectAt(101);
        Volatile.Write(ref statusTimestamp, 102);

        await Assert.ThrowsAsync<IOException>(async () =>
            await pool.GetConnectionAsync("controller-a", 19093));

        BrokerConnectionStatus status = ((IConnectionPoolStatusSource)pool).GetEndpointConnectionStatus(
            [new ConnectionStatusEndpoint(2, "controller-a", 19093)]).Single();
        await Assert.That(status.State).IsEqualTo(BrokerConnectionState.Disconnected);
        await Assert.That(status.LastSuccessfulRequestAtUtc).IsNotNull();
        await Assert.That(GetEndpointStateChangeTimestamp(pool, "controller-a", 19093)).IsEqualTo(101);
        await Assert.That(GetEndpointSuccessfulRequestTimestamp(pool, "controller-a", 19093)).IsEqualTo(99);
    }

    [Test]
    public async Task StatusSnapshot_RecordsControllerEndpointClosure()
    {
        long statusTimestamp = 100;
        var connection = new TestIdleConnection(-1, "controller-a", 19093)
        {
            LastSuccessfulRequestTimestampMs = 99
        };
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => ValueTask.FromResult<IKafkaConnection>(connection),
            statusTimestampProvider: () => Volatile.Read(ref statusTimestamp));
        _ = await pool.GetConnectionAsync("controller-a", 19093);
        Volatile.Write(ref statusTimestamp, 101);

        await pool.CloseAllAsync();

        BrokerConnectionStatus status = ((IConnectionPoolStatusSource)pool).GetEndpointConnectionStatus(
            [new ConnectionStatusEndpoint(2, "controller-a", 19093)]).Single();
        await Assert.That(status.State).IsEqualTo(BrokerConnectionState.Disconnected);
        await Assert.That(status.ConnectionCount).IsEqualTo(0);
        await Assert.That(status.LastConnectionStateChangeAtUtc).IsNotNull();
        await Assert.That(GetEndpointStateChangeTimestamp(pool, "controller-a", 19093)).IsEqualTo(101);
        await Assert.That(GetEndpointSuccessfulRequestTimestamp(pool, "controller-a", 19093)).IsEqualTo(99);
    }

    [Test]
    public async Task StatusSnapshot_RecordsOnlyRepresentedBrokerClosures()
    {
        long statusTimestamp = 100;
        var connection = new TestIdleConnection(7, "broker-a", 9092)
        {
            LastSuccessfulRequestTimestampMs = 99
        };
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => ValueTask.FromResult<IKafkaConnection>(connection),
            statusTimestampProvider: () => Volatile.Read(ref statusTimestamp));
        pool.RegisterBroker(7, "broker-a", 9092);
        pool.RegisterBroker(8, "broker-b", 9093);
        _ = await pool.GetConnectionAsync(7);
        Volatile.Write(ref statusTimestamp, 101);

        await pool.CloseAllAsync();

        await Assert.That(GetBrokerStateChangeTimestamp(pool, 7)).IsEqualTo(101);
        await Assert.That(GetBrokerSuccessfulRequestTimestamp(pool, 7)).IsEqualTo(99);
        await Assert.That(GetBrokerStateChangeTimestamp(pool, 8)).IsEqualTo(100);
    }

    [Test]
    public async Task StatusSnapshot_ReportsControllerEndpointConnectionFailure()
    {
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions
            {
                ReconnectBackoff = TimeSpan.FromMilliseconds(1),
                ReconnectBackoffMax = TimeSpan.FromMilliseconds(1)
            },
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) =>
                ValueTask.FromException<IKafkaConnection>(new IOException("controller refused")));

        await Assert.ThrowsAsync<IOException>(async () =>
            await pool.GetConnectionAsync("controller-a", 19093));

        BrokerConnectionStatus status = ((IConnectionPoolStatusSource)pool).GetEndpointConnectionStatus(
            [new ConnectionStatusEndpoint(2, "controller-a", 19093)]).Single();

        await Assert.That(status.BrokerId).IsEqualTo(2);
        await Assert.That(status.State).IsEqualTo(BrokerConnectionState.Disconnected);
        await Assert.That(status.LastConnectionStateChangeAtUtc).IsNull();
        await Assert.That(status.LastError).IsEqualTo("controller refused");
        await Assert.That(status.LastErrorAtUtc).IsNotNull();
    }

    [Test]
    public async Task StatusSnapshot_ReportsLatestFailureAcrossControllerEndpointAlias()
    {
        long statusTimestamp = 100;
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions
            {
                ReconnectBackoff = TimeSpan.FromMilliseconds(1),
                ReconnectBackoffMax = TimeSpan.FromMilliseconds(1)
            },
            connectionsPerBroker: 1,
            connectionFactory: (_, host, _, _, _) =>
                ValueTask.FromException<IKafkaConnection>(new IOException($"{host} refused")),
            statusTimestampProvider: () => Volatile.Read(ref statusTimestamp));

        Volatile.Write(ref statusTimestamp, 101);
        await Assert.ThrowsAsync<IOException>(async () =>
            await pool.GetConnectionAsync("controller-a", 19093));
        await Assert.ThrowsAsync<IOException>(async () =>
            await pool.GetConnectionAsync("controller-alias", 29093));

        BrokerConnectionStatus status = ((IConnectionPoolStatusSource)pool).GetEndpointConnectionStatus(
            [new ConnectionStatusEndpoint(
                2,
                "controller-a",
                19093,
                [new ConnectionStatusEndpointAlias("controller-alias", 29093)])]).Single();

        await Assert.That(status.LastConnectionStateChangeAtUtc).IsNull();
        await Assert.That(status.LastError).IsEqualTo("controller-alias refused");
        await Assert.That(status.LastErrorAtUtc).IsNotNull();
    }

    [Test]
    public async Task RuntimeState_ConcurrentFailuresPublishCoherentLatestTuple()
    {
        Type stateType = typeof(ConnectionPool).GetNestedType(
            "BrokerConnectionRuntimeState",
            BindingFlags.NonPublic)!;
        using var timestamp = new ThreadLocal<long>();
        Func<long> timestampProvider = () => timestamp.Value;
        object state = Activator.CreateInstance(
            stateType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [timestampProvider, false],
            culture: null)!;
        MethodInfo recordFailure = stateType.GetMethod("RecordFailure")!;
        PropertyInfo lastFailure = stateType.GetProperty("LastFailure")!;
        Type failureType = typeof(ConnectionPool).GetNestedType("FailureInfo", BindingFlags.NonPublic)!;
        PropertyInfo sequenceProperty = failureType.GetProperty("Sequence")!;
        PropertyInfo timestampProperty = failureType.GetProperty("TimestampMs")!;
        PropertyInfo errorProperty = failureType.GetProperty("Error")!;
        var mismatches = new ConcurrentQueue<string>();

        Parallel.For(1, 1_001, sequence =>
        {
            timestamp.Value = sequence;
            recordFailure.Invoke(state, [$"failure-{sequence}", (long)sequence]);

            object failure = lastFailure.GetValue(state)!;
            long publishedSequence = (long)sequenceProperty.GetValue(failure)!;
            long publishedTimestamp = (long)timestampProperty.GetValue(failure)!;
            string publishedError = (string)errorProperty.GetValue(failure)!;
            if (publishedTimestamp != publishedSequence ||
                publishedError != $"failure-{publishedSequence}")
            {
                mismatches.Enqueue(
                    $"{publishedError}/{publishedTimestamp}/{publishedSequence}");
            }
        });

        object finalFailure = lastFailure.GetValue(state)!;
        long finalSequence = (long)sequenceProperty.GetValue(finalFailure)!;
        await Assert.That(mismatches).IsEmpty();
        await Assert.That(finalSequence).IsEqualTo(1_000);
    }

    [Test]
    public async Task StatusSnapshot_ResolvesControllerEndpointAliasWithDifferentHostnameCasing()
    {
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions
            {
                ReconnectBackoff = TimeSpan.FromMilliseconds(1),
                ReconnectBackoffMax = TimeSpan.FromMilliseconds(1)
            },
            connectionsPerBroker: 1,
            connectionFactory: (_, host, _, _, _) =>
                ValueTask.FromException<IKafkaConnection>(new IOException($"{host} refused")));

        await Assert.ThrowsAsync<IOException>(async () =>
            await pool.GetConnectionAsync("CONTROLLER-A", 19093));

        BrokerConnectionStatus status = ((IConnectionPoolStatusSource)pool).GetEndpointConnectionStatus(
            [new ConnectionStatusEndpoint(
                2,
                "controller-a",
                19093,
                [new ConnectionStatusEndpointAlias("CONTROLLER-A", 19093)])]).Single();

        await Assert.That(status.State).IsEqualTo(BrokerConnectionState.Disconnected);
        await Assert.That(status.LastError).IsEqualTo("CONTROLLER-A refused");
        await Assert.That(status.LastErrorAtUtc).IsNotNull();
    }

    [Test]
    public async Task StatusSnapshot_ExcludesBrokersRemovedByMetadata()
    {
        await using var pool = new ConnectionPool("status-test");
        pool.RegisterBroker(1, "removed-broker", 9092);
        pool.RegisterBroker(2, "current-broker", 9093);
        var statusSource = (IConnectionPoolStatusSource)pool;

        statusSource.UpdateBrokerStatusSnapshot([2]);
        IReadOnlyList<BrokerConnectionStatus> status = statusSource.GetBrokerConnectionStatus();

        await Assert.That(status.Select(static broker => broker.BrokerId)).IsEquivalentTo([2]);
    }

    [Test]
    public async Task GetConnectionAsync_DisposedPool_ThrowsObjectDisposedException()
    {
        var pool = new ConnectionPool("test-client");
        await pool.DisposeAsync();

        Func<Task> act = () => pool.GetConnectionAsync(0).AsTask();

        await Assert.That(act).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task DisposeAsync_StopsPendingIdleReaperPromptly()
    {
        var pool = new ConnectionPool("test-client");

        Task disposal = pool.DisposeAsync().AsTask();

        await disposal.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(disposal.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task GetConnectionAsync_UnknownBrokerId_ThrowsInvalidOperationException()
    {
        await using var pool = new ConnectionPool("test-client");

        Func<Task> act = () => pool.GetConnectionAsync(999).AsTask();

        await Assert.That(act).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task RegisterBroker_ThenGetConnection_UsesRegisteredBrokerInfo()
    {
        await using var pool = new ConnectionPool("test-client");

        // Register a broker that doesn't actually exist - connection will fail
        pool.RegisterBroker(1, "nonexistent-host-12345.invalid", 9092);

        // Should not throw InvalidOperationException("Unknown broker ID")
        // but will fail to connect
        Func<Task> act = () => pool.GetConnectionAsync(1).AsTask();

        // Will throw because it can't connect, but NOT "Unknown broker ID"
        await Assert.That(act).Throws<Exception>();
    }

    [Test]
    public async Task DisposeAsync_CalledMultipleTimes_DoesNotThrow()
    {
        var pool = new ConnectionPool("test-client");

        await pool.DisposeAsync();
        await pool.DisposeAsync();
        await pool.DisposeAsync();
    }

    [Test]
    public async Task GetConnectionByHostPort_DisposedPool_ThrowsObjectDisposedException()
    {
        var pool = new ConnectionPool("test-client");
        await pool.DisposeAsync();

        Func<Task> act = () => pool.GetConnectionAsync("localhost", 9092).AsTask();

        await Assert.That(act).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task RegisterBroker_SameIdTwice_OverwritesWithoutError()
    {
        await using var pool = new ConnectionPool("test-client");

        pool.RegisterBroker(1, "host-a", 9092);
        pool.RegisterBroker(1, "host-b", 9093);

        // Should not throw - the second registration overwrites the first
    }

    [Test]
    public async Task GetConnectionAsync_EndpointChanged_ReplacesCachedConnection()
    {
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                IKafkaConnection connection = CreateConnectedConnection(brokerId, host, port);
                return new ValueTask<IKafkaConnection>(connection);
            });
        await using (pool)
        {
            pool.RegisterBroker(1, "host-a", 9092);
            IKafkaConnection original = await pool.GetConnectionAsync(1);

            await Assert.That(pool.GetConnectionCreationTotal()).IsEqualTo(1L);
            await Assert.That(await pool.GetConnectionAsync(1)).IsSameReferenceAs(original);
            await Assert.That(pool.GetConnectionCreationTotal()).IsEqualTo(1L);

            pool.RegisterBroker(1, "host-b", 9093);
            IKafkaConnection replacement = await pool.GetConnectionAsync(1);

            await Assert.That(pool.GetConnectionCreationTotal()).IsEqualTo(2L);
            await Assert.That(replacement).IsNotSameReferenceAs(original);
            await Assert.That(replacement.Host).IsEqualTo("host-b");
            await Assert.That(replacement.Port).IsEqualTo(9093);
            await original.Received(1).DisposeAsync();
        }
    }

    [Test]
    [Timeout(5_000)]
    public async Task RegisterBroker_EndpointChange_DoesNotRetireFreshReplacement(
        CancellationToken cancellationToken)
    {
        var endpointUpdated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRegistration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connections = new List<IKafkaConnection>();
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                IKafkaConnection connection = CreateConnectedConnection(brokerId, host, port);
                connections.Add(connection);
                return ValueTask.FromResult(connection);
            },
            brokerEndpointUpdated: () =>
            {
                endpointUpdated.TrySetResult();
                releaseRegistration.Task.GetAwaiter().GetResult();
            });

        await using (pool)
        {
            pool.RegisterBroker(1, "host-a", 9092);
            IKafkaConnection original = await pool.GetConnectionAsync(1, cancellationToken);
            original.IsConnected.Returns(false);

            var registration = Task.Run(
                () => pool.RegisterBroker(1, "host-b", 9093),
                cancellationToken);
            try
            {
                await endpointUpdated.Task.WaitAsync(cancellationToken);
                IKafkaConnection replacement = await pool.GetConnectionAsync(1, cancellationToken);

                releaseRegistration.SetResult();
                await registration.WaitAsync(cancellationToken);

                await Assert.That(replacement.Host).IsEqualTo("host-b");
                await replacement.DidNotReceive().DisposeAsync();
            }
            finally
            {
                releaseRegistration.TrySetResult();
            }
        }

        await Assert.That(connections).Count().IsEqualTo(2);
    }

    [Test]
    [Timeout(10_000)]
    public async Task GetConnectionAsync_EndpointChangesDuringSetup_DiscardsConnectionToPreviousEndpoint(
        CancellationToken cancellationToken)
    {
        // RetireBrokerConnections only sees published connections. A setup that started for the
        // previous endpoint and finishes after the move must not be published under the broker ID.
        var setupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSetup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connections = new List<IKafkaConnection>();
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: async (brokerId, host, port, _, factoryToken) =>
            {
                IKafkaConnection connection = CreateConnectedConnection(brokerId, host, port);
                connections.Add(connection);
                if (host == "host-a")
                {
                    setupEntered.TrySetResult();
                    await releaseSetup.Task.WaitAsync(factoryToken);
                }

                return connection;
            });

        await using (pool)
        {
            pool.RegisterBroker(1, "host-a", 9092);
            Task<IKafkaConnection> staleAttempt = pool.GetConnectionAsync(1, cancellationToken).AsTask();
            await setupEntered.Task.WaitAsync(cancellationToken);

            pool.RegisterBroker(1, "host-b", 9093);
            releaseSetup.SetResult();

            await Assert.That(async () => await staleAttempt).Throws<BrokerEndpointChangedException>();
            await connections[0].Received(1).DisposeAsync();

            IKafkaConnection current = await pool.GetConnectionAsync(1, cancellationToken);
            await Assert.That(current.Host).IsEqualTo("host-b");
            await Assert.That(current.Port).IsEqualTo(9093);
            await Assert.That(await pool.GetConnectionAsync(1, cancellationToken)).IsSameReferenceAs(current);
        }

        await Assert.That(connections).Count().IsEqualTo(2);
    }

    [Test]
    [Timeout(10_000)]
    public async Task GetConnectionAsync_StaleSetupFinishesAfterSiblingServedNewEndpoint_KeepsSibling(
        CancellationToken cancellationToken)
    {
        // The stale setup must retire exactly itself: the sibling's connection for the current
        // endpoint stays published by ID and by endpoint, and the stale socket is disposed.
        var setupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSetup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connections = new List<IKafkaConnection>();
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: async (brokerId, host, port, _, factoryToken) =>
            {
                IKafkaConnection connection = CreateConnectedConnection(brokerId, host, port);
                connections.Add(connection);
                if (host == "host-a")
                {
                    setupEntered.TrySetResult();
                    await releaseSetup.Task.WaitAsync(factoryToken);
                }

                return connection;
            });

        await using (pool)
        {
            pool.RegisterBroker(1, "host-a", 9092);
            Task<IKafkaConnection> staleAttempt = pool.GetConnectionAsync(1, cancellationToken).AsTask();
            await setupEntered.Task.WaitAsync(cancellationToken);

            pool.RegisterBroker(1, "host-b", 9093);
            IKafkaConnection sibling = await pool.GetConnectionAsync(1, cancellationToken);
            await Assert.That(sibling.Host).IsEqualTo("host-b");

            releaseSetup.SetResult();
            await Assert.That(async () => await staleAttempt).Throws<BrokerEndpointChangedException>();

            await connections[0].Received(1).DisposeAsync();
            await sibling.DidNotReceive().DisposeAsync();
            await Assert.That(await pool.GetConnectionAsync(1, cancellationToken)).IsSameReferenceAs(sibling);
            await Assert.That(await pool.GetConnectionAsync("host-b", 9093, cancellationToken)).IsSameReferenceAs(sibling);
            await Assert.That(pool.GetConnectionCreationTotal()).IsEqualTo(2L);
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task GetConnectionAsync_BrokerMovesWhileWaitingForCreationLock_DoesNotServeCachedPreviousEndpoint(
        CancellationToken cancellationToken)
    {
        // A by-ID call resolves its endpoint before the creation lock wait. A bootstrap socket
        // for that endpoint may still be cached after the broker moved; the call must retry
        // against the current registration instead of publishing the old socket under the ID.
        var setupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSetup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int hostACalls = 0;
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: async (brokerId, host, port, _, factoryToken) =>
            {
                if (host == "host-a" && Interlocked.Increment(ref hostACalls) == 2)
                {
                    setupEntered.TrySetResult();
                    await releaseSetup.Task.WaitAsync(factoryToken);
                }

                return CreateConnectedConnection(brokerId, host, port);
            });

        await using (pool)
        {
            pool.RegisterBroker(1, "host-a", 9092);
            IKafkaConnection bootstrap = await pool.GetConnectionAsync("host-a", 9092, cancellationToken);
            bootstrap.IsConnected.Returns(false);

            // The bootstrap re-creation holds the host-a creation lock while the by-ID call
            // resolves host-a and queues behind it.
            Task<IKafkaConnection> bootstrapRecreate = pool.GetConnectionAsync("host-a", 9092, cancellationToken).AsTask();
            await setupEntered.Task.WaitAsync(cancellationToken);
            Task<IKafkaConnection> staleAttempt = pool.GetConnectionAsync(1, cancellationToken).AsTask();

            pool.RegisterBroker(1, "host-b", 9093);
            releaseSetup.SetResult();
            IKafkaConnection recreated = await bootstrapRecreate;

            await Assert.That(async () => await staleAttempt).Throws<BrokerEndpointChangedException>();
            IKafkaConnection current = await pool.GetConnectionAsync(1, cancellationToken);
            await Assert.That(current.Host).IsEqualTo("host-b");
            await Assert.That(await pool.GetConnectionAsync("host-a", 9092, cancellationToken)).IsSameReferenceAs(recreated);
            await recreated.DidNotReceive().DisposeAsync();
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task GetConnectionByIndexAsync_StaleGroupSetupFinishesAfterMove_RetiresItselfAndSiblingCreatesNewGroup(
        CancellationToken cancellationToken)
    {
        // Group creation for one broker ID is serialized, so the sibling for the new endpoint
        // waits until the stale setup publishes, sees the move and retires its own group.
        var setupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSetup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connections = new List<IKafkaConnection>();
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 2,
            connectionFactory: async (brokerId, host, port, _, factoryToken) =>
            {
                IKafkaConnection connection = CreateConnectedConnection(brokerId, host, port);
                lock (connections)
                {
                    connections.Add(connection);
                }

                if (host == "host-a")
                {
                    setupEntered.TrySetResult();
                    await releaseSetup.Task.WaitAsync(factoryToken);
                }

                return connection;
            });

        await using (pool)
        {
            pool.RegisterBroker(1, "host-a", 9092);
            Task<IKafkaConnection> staleAttempt = pool.GetConnectionByIndexAsync(1, 0, cancellationToken).AsTask();
            await setupEntered.Task.WaitAsync(cancellationToken);

            pool.RegisterBroker(1, "host-b", 9093);
            Task<IKafkaConnection> siblingAttempt = pool.GetConnectionByIndexAsync(1, 0, cancellationToken).AsTask();

            releaseSetup.SetResult();
            await Assert.That(async () => await staleAttempt).Throws<BrokerEndpointChangedException>();
            IKafkaConnection sibling = await siblingAttempt;
            await Assert.That(sibling.Host).IsEqualTo("host-b");

            await sibling.DidNotReceive().DisposeAsync();
            await Assert.That(await pool.GetConnectionByIndexAsync(1, 0, cancellationToken)).IsSameReferenceAs(sibling);
            IKafkaConnection[] stale;
            lock (connections)
            {
                stale = connections.Where(connection => connection.Host == "host-a").ToArray();
            }

            await Assert.That(stale).Count().IsGreaterThan(0);
            foreach (IKafkaConnection connection in stale)
            {
                await connection.Received(1).DisposeAsync();
            }
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task GetConnectionAsync_SetupPublishesInsideRegistrationWindow_RetiresItself(
        CancellationToken cancellationToken)
    {
        // RegisterBroker updates the registration, then scans what is published. A setup that
        // publishes between those two steps is invisible to the scan and must retire itself.
        var setupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSetup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registrationUpdated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRegistration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connections = new List<IKafkaConnection>();
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: async (brokerId, host, port, _, factoryToken) =>
            {
                IKafkaConnection connection = CreateConnectedConnection(brokerId, host, port);
                connections.Add(connection);
                if (host == "host-a")
                {
                    setupEntered.TrySetResult();
                    await releaseSetup.Task.WaitAsync(factoryToken);
                }

                return connection;
            },
            brokerEndpointUpdated: () =>
            {
                registrationUpdated.TrySetResult();
                releaseRegistration.Task.GetAwaiter().GetResult();
            });

        await using (pool)
        {
            pool.RegisterBroker(1, "host-a", 9092);
            Task<IKafkaConnection> staleAttempt = pool.GetConnectionAsync(1, cancellationToken).AsTask();
            await setupEntered.Task.WaitAsync(cancellationToken);

            var registration = Task.Run(
                () => pool.RegisterBroker(1, "host-b", 9093),
                cancellationToken);
            try
            {
                await registrationUpdated.Task.WaitAsync(cancellationToken);
                releaseSetup.SetResult();

                await Assert.That(async () => await staleAttempt).Throws<BrokerEndpointChangedException>();
                await connections[0].Received(1).DisposeAsync();
            }
            finally
            {
                releaseRegistration.TrySetResult();
            }

            await registration.WaitAsync(cancellationToken);
            IKafkaConnection current = await pool.GetConnectionAsync(1, cancellationToken);
            await Assert.That(current.Host).IsEqualTo("host-b");
            await Assert.That(await pool.GetConnectionAsync(1, cancellationToken)).IsSameReferenceAs(current);
        }

        await Assert.That(connections).Count().IsEqualTo(2);
    }

    [Test]
    [Timeout(10_000)]
    public async Task GetConnectionByIndexAsync_EndpointChangesDuringReplacement_DiscardsConnectionToPreviousEndpoint(
        CancellationToken cancellationToken)
    {
        var setupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSetup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int staleReplacements = 0;
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 2,
            connectionFactory: async (brokerId, host, port, index, factoryToken) =>
            {
                IKafkaConnection connection = CreateConnectedConnection(brokerId, host, port);
                // The second setup for slot 0 on the old endpoint is the replacement under test.
                if (host == "host-a" && index == 0 && Interlocked.Increment(ref staleReplacements) == 2)
                {
                    setupEntered.TrySetResult();
                    await releaseSetup.Task.WaitAsync(factoryToken);
                }

                return connection;
            });

        await using (pool)
        {
            pool.RegisterBroker(1, "host-a", 9092);
            IKafkaConnection original = await pool.GetConnectionByIndexAsync(1, 0, cancellationToken);
            original.IsConnected.Returns(false);

            Task<IKafkaConnection> staleAttempt = pool.GetConnectionByIndexAsync(1, 0, cancellationToken).AsTask();
            await setupEntered.Task.WaitAsync(cancellationToken);

            // The move removes the old group; a sibling then creates the new endpoint's group
            // under the same broker ID before the stale replacement can store into it.
            pool.RegisterBroker(1, "host-b", 9093);
            IKafkaConnection current = await pool.GetConnectionByIndexAsync(1, 0, cancellationToken);
            releaseSetup.SetResult();

            await Assert.That(async () => await staleAttempt).Throws<BrokerEndpointChangedException>();
            await Assert.That(current.Host).IsEqualTo("host-b");
            await Assert.That(await pool.GetConnectionByIndexAsync(1, 0, cancellationToken)).IsSameReferenceAs(current);
        }
    }

    [Test]
    public async Task GetConnectionAsync_EndpointChanged_ReplacesCachedConnectionGroup()
    {
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 2,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                IKafkaConnection connection = CreateConnectedConnection(brokerId, host, port);
                return new ValueTask<IKafkaConnection>(connection);
            });
        await using (pool)
        {
            pool.RegisterBroker(1, "host-a", 9092);
            IKafkaConnection original = await pool.GetConnectionAsync(1);

            pool.RegisterBroker(1, "host-b", 9093);
            IKafkaConnection replacement = await pool.GetConnectionByIndexAsync(1, 0);

            await Assert.That(replacement).IsNotSameReferenceAs(original);
            await Assert.That(replacement.Host).IsEqualTo("host-b");
            await Assert.That(replacement.Port).IsEqualTo(9093);
            await original.Received(1).DisposeAsync();
        }
    }

    [Test]
    [Timeout(5_000)]
    public async Task RegisterBroker_EndpointChange_RetiresMixedConnectionGroup(
        CancellationToken cancellationToken)
    {
        var endpointUpdated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRegistration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 2,
            connectionFactory: (brokerId, host, port, _, _) =>
                ValueTask.FromResult(CreateConnectedConnection(brokerId, host, port)),
            brokerEndpointUpdated: () =>
            {
                endpointUpdated.TrySetResult();
                releaseRegistration.Task.GetAwaiter().GetResult();
            });

        pool.RegisterBroker(1, "host-a", 9092);
        IKafkaConnection oldFirst = await pool.GetConnectionByIndexAsync(1, 0, cancellationToken);
        IKafkaConnection oldSecond = await pool.GetConnectionByIndexAsync(1, 1, cancellationToken);
        oldFirst.IsConnected.Returns(false);

        var registration = Task.Run(
            () => pool.RegisterBroker(1, "host-b", 9093),
            cancellationToken);
        IKafkaConnection replacement;
        try
        {
            await endpointUpdated.Task.WaitAsync(cancellationToken);
            replacement = await pool.GetConnectionByIndexAsync(1, 0, cancellationToken);
        }
        finally
        {
            releaseRegistration.TrySetResult();
        }

        await registration.WaitAsync(cancellationToken);
        IKafkaConnection fresh = await pool.GetConnectionByIndexAsync(1, 0, cancellationToken);
        await pool.DisposeAsync();

        await Assert.That(replacement.Host).IsEqualTo("host-b");
        await Assert.That(fresh).IsNotSameReferenceAs(replacement);
        await oldSecond.Received(1).DisposeAsync();
        await replacement.Received(1).DisposeAsync();
    }

    [Test]
    public async Task DisposeAsync_ForceDisposesTrackedRetiredConnection()
    {
        var retired = new TestIdleConnection(1, "host-a", 9092);
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, host, port, _, _) =>
                ValueTask.FromResult<IKafkaConnection>(host == "host-a"
                    ? retired
                    : new TestIdleConnection(1, host, port)));

        pool.RegisterBroker(1, "host-a", 9092);
        _ = await pool.GetConnectionAsync(1);
        await Assert.That(KafkaConnectionLease.TryAcquire(retired, out KafkaConnectionLease lease)).IsTrue();
        pool.RegisterBroker(1, "host-b", 9093);

        await pool.DisposeAsync();

        await Assert.That(retired.DisposeCount).IsEqualTo(1);
        lease.Dispose();
    }

    // DisposeAsync used to dispose _scaleLock while a scale-up still held it, so the scale-up's
    // Release threw the semaphore's ObjectDisposedException over its own outcome.
    [Test]
    [Timeout(10_000)]
    public async Task DisposeAsync_WhileScaleUpHoldsScaleLock_ScaleUpFailsAsPoolDisposedAndDisposesItsConnections(
        CancellationToken cancellationToken)
    {
        var created = new System.Collections.Concurrent.ConcurrentBag<TestIdleConnection>();
        int factoryCalls = 0;
        var bothFactoriesEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions { ConnectionsMaxIdleMs = -1 },
            connectionsPerBroker: 1,
            connectionFactory: async (_, host, port, _, _) =>
            {
                if (Interlocked.Increment(ref factoryCalls) == 2)
                {
                    bothFactoriesEntered.TrySetResult();
                }
                // Ignores its token, like a handshake that finishes after the pool is gone.
                await releaseFactory.Task.ConfigureAwait(false);
                var connection = new TestIdleConnection(1, host, port);
                created.Add(connection);
                return connection;
            });
        pool.RegisterBroker(1, "host-a", 9092);

        Task<int> scaleUp = pool.ScaleConnectionGroupAsync(1, 2, cancellationToken).AsTask();
        await bothFactoriesEntered.Task.WaitAsync(cancellationToken);

        await pool.DisposeAsync().AsTask().WaitAsync(cancellationToken);
        releaseFactory.TrySetResult();

        ObjectDisposedException? exception = await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await scaleUp.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));

        // The pool's disposal, not the semaphore's.
        await Assert.That(exception!.ObjectName).IsEqualTo(nameof(ConnectionPool));

        // Disposal ends the scale-up without waiting for its factories, so the connections they
        // return late are disposed as they arrive.
        using var lateDisposalDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lateDisposalDeadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (created.Count < 2 || created.Any(static connection => connection.DisposeCount == 0))
        {
            await Task.Delay(10, lateDisposalDeadline.Token);
        }
    }

    // A scale-up that published after disposal began, but before CloseAllAsync walked the groups,
    // used to unpublish the whole extended group while disposing only the connections it had just
    // created. The existing connections it copied in were then unreachable and never disposed.
    [Test]
    [Timeout(10_000)]
    public async Task DisposeAsync_ScaleUpPublishingBeforeCloseAllWalks_ExistingConnectionsAreStillDisposed(
        CancellationToken cancellationToken)
    {
        using var reaperGate = new ManualResetEventSlim();
        var reaperHoldsDisposeLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int blockNextReaperRead = 0;
        var existing = new TestIdleConnection(1, "host-a", 9092)
        {
            PendingRequestCountProvider = () =>
            {
                if (Interlocked.Exchange(ref blockNextReaperRead, 0) == 1)
                {
                    reaperHoldsDisposeLock.TrySetResult();
                    reaperGate.Wait();
                }

                return 1;
            }
        };

        // Disposal cancels a scale-up that is still waiting for its setups, and the setup it
        // abandons is disposed in the background whenever it returns. To reach the publish, the
        // scale-up has to be past that wait when disposal begins. Its connection is checked twice:
        // once by the setup attempt, then by the scale-up itself after every setup has finished.
        // The second check holds the scale-up there until disposal has begun.
        using var scaleUpGate = new ManualResetEventSlim();
        var scaleUpChecksAdded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int addedChecks = 0;
        var added = new TestIdleConnection(1, "host-a", 9092)
        {
            IsConnectedRead = () =>
            {
                if (Interlocked.Increment(ref addedChecks) == 2)
                {
                    scaleUpChecksAdded.TrySetResult();
                    scaleUpGate.Wait();
                }
            }
        };
        int factoryCalls = 0;
        var pool = new ConnectionPool(
            clientId: "test-client",
            // Long enough that the background reaper never ticks during the test.
            connectionOptions: new ConnectionOptions { ConnectionsMaxIdleMs = 600_000 },
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) =>
                ValueTask.FromResult<IKafkaConnection>(
                    Interlocked.Increment(ref factoryCalls) == 1 ? existing : added));
        pool.RegisterBroker(1, "host-a", 9092);
        await pool.ScaleConnectionGroupAsync(1, 1, cancellationToken);

        // An idle-reap pass holds the dispose lock, so CloseAllAsync cannot walk the groups yet.
        Volatile.Write(ref blockNextReaperRead, 1);
        Task<int> reap = Task.Run(async () => await pool.ReapIdleConnectionsAsync(), cancellationToken);
        await reaperHoldsDisposeLock.Task.WaitAsync(cancellationToken);

        Task<int> scaleUp = Task.Run(
            async () => await pool.ScaleConnectionGroupAsync(1, 2, cancellationToken),
            cancellationToken);
        await scaleUpChecksAdded.Task.WaitAsync(cancellationToken);

        // DisposeAsync marks the pool disposed before its first await, then waits for the lock.
        Task disposal = pool.DisposeAsync().AsTask();

        // The scale-up publishes [existing, added] and then sees the pool disposed.
        scaleUpGate.Set();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await scaleUp.WaitAsync(cancellationToken));

        reaperGate.Set();
        await reap.WaitAsync(cancellationToken);
        await disposal.WaitAsync(cancellationToken);

        await Assert.That(added.DisposeCount).IsGreaterThanOrEqualTo(1);
        await Assert.That(existing.DisposeCount).IsGreaterThanOrEqualTo(1);
    }

    // 1 = single-connection path, 2 = connection-group path.
    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Timeout(10_000)]
    public async Task DisposeAsync_CompletingWhileSetupPublishes_DisposesPublishedConnection(
        int connectionsPerBroker,
        CancellationToken cancellationToken)
    {
        var connection = new TestIdleConnection(1, "host-a", 9092);
        var siblings = new System.Collections.Concurrent.ConcurrentBag<TestIdleConnection>();
        ConnectionPool pool = null!;
        Task? disposal = null;
        pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions { ConnectionsMaxIdleMs = -1 },
            connectionsPerBroker: connectionsPerBroker,
            connectionFactory: (_, _, _, index, _) =>
            {
                // The pool closes every connection it has published while this setup is
                // finishing, so the result lands after CloseAllAsync has already run.
                disposal ??= pool.DisposeAsync().AsTask();
                if (index == 0)
                {
                    return ValueTask.FromResult<IKafkaConnection>(connection);
                }

                var sibling = new TestIdleConnection(1, "host-a", 9092);
                siblings.Add(sibling);
                return ValueTask.FromResult<IKafkaConnection>(sibling);
            });
        pool.RegisterBroker(1, "host-a", 9092);

        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await pool.GetConnectionAsync(1, cancellationToken));

        await disposal!.WaitAsync(cancellationToken);
        await Assert.That(connection.DisposeCount).IsGreaterThanOrEqualTo(1);
        foreach (TestIdleConnection sibling in siblings)
        {
            await Assert.That(sibling.DisposeCount).IsGreaterThanOrEqualTo(1);
        }
    }

    [Test]
    public async Task RegisterBroker_MultipleBrokers_AllRegistered()
    {
        await using var pool = new ConnectionPool("test-client");

        pool.RegisterBroker(0, "broker-0", 9092);
        pool.RegisterBroker(1, "broker-1", 9092);
        pool.RegisterBroker(2, "broker-2", 9092);

        // All should be registered without error
    }

    [Test]
    public async Task RemoveConnectionAsync_UnknownBroker_DoesNotThrow()
    {
        await using var pool = new ConnectionPool("test-client");

        // Removing a non-existent broker should be a no-op
        await pool.RemoveConnectionAsync(999);
    }

    [Test]
    public async Task RemoveConnectionAsync_RegisteredBrokerWithoutConnection_DoesNotRecordStateChange()
    {
        long statusTimestamp = 100;
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => throw new InvalidOperationException("Connection not expected"),
            statusTimestampProvider: () => Volatile.Read(ref statusTimestamp));
        pool.RegisterBroker(7, "broker-a", 9092);
        Volatile.Write(ref statusTimestamp, 101);

        await pool.RemoveConnectionAsync(7);

        await Assert.That(GetBrokerStateChangeTimestamp(pool, 7)).IsEqualTo(100);
    }

    [Test]
    public async Task RemoveConnectionAsync_RecordsStatusBeforeSlowDisposalCompletes()
    {
        long statusTimestamp = 100;
        var disposalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new TestIdleConnection(7, "broker-a", 9092)
        {
            LastSuccessfulRequestTimestampMs = 99,
            DisposalStarted = disposalStarted,
            DisposalRelease = releaseDisposal.Task
        };
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => ValueTask.FromResult<IKafkaConnection>(connection),
            statusTimestampProvider: () => Volatile.Read(ref statusTimestamp));
        pool.RegisterBroker(7, "broker-a", 9092);
        _ = await pool.GetConnectionAsync(7);
        Volatile.Write(ref statusTimestamp, 101);

        Task removal = pool.RemoveConnectionAsync(7).AsTask();
        await disposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        BrokerConnectionStatus status = ((IConnectionPoolStatusSource)pool).GetBrokerConnectionStatus().Single();
        await Assert.That(removal.IsCompleted).IsFalse();
        await Assert.That(status.State).IsEqualTo(BrokerConnectionState.Disconnected);
        await Assert.That(GetBrokerStateChangeTimestamp(pool, 7)).IsEqualTo(101);
        await Assert.That(GetBrokerSuccessfulRequestTimestamp(pool, 7)).IsEqualTo(99);
        await Assert.That(GetEndpointStateChangeTimestamp(pool, "broker-a", 9092)).IsEqualTo(101);
        await Assert.That(GetEndpointSuccessfulRequestTimestamp(pool, "broker-a", 9092)).IsEqualTo(99);

        releaseDisposal.TrySetResult();
        await removal.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task CloseAllAsync_EmptyPool_DoesNotThrow()
    {
        await using var pool = new ConnectionPool("test-client");

        await pool.CloseAllAsync();
    }

    [Test]
    public async Task CloseAllAsync_DoesNotDisposeSharedPipeMemoryPool()
    {
        var pool = new ConnectionPool("test-client");
        MemoryPool<byte> sharedPool = GetSharedPipeMemoryPool(pool);

        await pool.CloseAllAsync();

        using (IMemoryOwner<byte> owner = sharedPool.Rent(1))
        {
            await Assert.That(owner.Memory.Length).IsGreaterThanOrEqualTo(1);
        }

        await pool.DisposeAsync();
    }

    [Test]
    // PipeMemoryPoolTests floods the process-wide PipeMemoryPool.Create cache, which would
    // evict this configuration between the two pool constructions.
    [NotInParallel("PipeMemoryPoolCache")]
    public async Task ConnectionPools_WithSameConfiguration_SharePipeMemoryPool()
    {
        var first = new ConnectionPool("first-client");
        var second = new ConnectionPool("second-client");
        MemoryPool<byte> firstSharedPool = GetSharedPipeMemoryPool(first);
        MemoryPool<byte> secondSharedPool = GetSharedPipeMemoryPool(second);

        await first.DisposeAsync();

        await Assert.That(firstSharedPool).IsSameReferenceAs(secondSharedPool);
        using IMemoryOwner<byte> owner = secondSharedPool.Rent(1);
        await Assert.That(owner.Memory.Length).IsGreaterThanOrEqualTo(1);

        await second.DisposeAsync();
    }

    [Test]
    public async Task CloseAllAsync_AfterDispose_ThrowsObjectDisposedException()
    {
        var pool = new ConnectionPool("test-client");
        await pool.DisposeAsync();

        // CloseAll after dispose throws because internal semaphore is disposed
        Func<Task> act = () => pool.CloseAllAsync().AsTask();

        await Assert.That(act).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task GetConnectionAsync_AfterCloseAll_CanReconnect()
    {
        await using var pool = new ConnectionPool("test-client");
        pool.RegisterBroker(1, "nonexistent-host-12345.invalid", 9092);

        await pool.CloseAllAsync();

        // After closing all connections, getting a connection should attempt
        // to create a new one (will fail because host doesn't exist, but
        // should not throw "Unknown broker ID")
        Func<Task> act = () => pool.GetConnectionAsync(1).AsTask();

        await Assert.That(act).Throws<Exception>();
    }

    [Test]
    public async Task GetConnectionByHostPort_UnreachableHost_ThrowsException()
    {
        await using var pool = new ConnectionPool("test-client");

        Func<Task> act = () => pool.GetConnectionAsync("nonexistent-host-12345.invalid", 9092).AsTask();

        await Assert.That(act).Throws<Exception>();
    }

    [Test]
    public async Task GetConnectionAsync_DisposedPoolByHostPort_ThrowsBeforeAttemptingConnect()
    {
        var pool = new ConnectionPool("test-client");
        await pool.DisposeAsync();

        // Should immediately throw ObjectDisposedException, not attempt to connect
        Func<Task> act = () => pool.GetConnectionAsync("localhost", 9092).AsTask();

        await Assert.That(act).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task GetConnectionAsync_DisposedPoolById_ThrowsBeforeAttemptingConnect()
    {
        var pool = new ConnectionPool("test-client");
        pool.RegisterBroker(1, "localhost", 9092);
        await pool.DisposeAsync();

        // Should immediately throw ObjectDisposedException, not attempt to connect
        Func<Task> act = () => pool.GetConnectionAsync(1).AsTask();

        await Assert.That(act).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task Constructor_NullClientId_DoesNotThrow()
    {
        await using var pool = new ConnectionPool();

        // Should create successfully with no client ID
        await Assert.That(pool).IsNotNull();
    }

    [Test]
    public async Task Constructor_CustomConnectionsPerBroker_DoesNotThrow()
    {
        await using var pool = new ConnectionPool("test-client", connectionsPerBroker: 4);

        await Assert.That(pool).IsNotNull();
    }

    [Test]
    public async Task Constructor_OAuthBearerConfig_CreatesSharedTokenProvider()
    {
        OAuthBearerConfig config = CreateOAuthBearerConfig();
        var options = new ConnectionOptions
        {
            SaslMechanism = SaslMechanism.OAuthBearer,
            OAuthBearerConfig = config
        };

        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: options,
            loggerFactory: null,
            connectionsPerBroker: 3);

        await Assert.That(pool.HasSharedOAuthBearerTokenProvider).IsTrue();
        await Assert.That(pool.EffectiveConnectionOptions).IsNotSameReferenceAs(options);
        await Assert.That((object?)pool.EffectiveConnectionOptions.OAuthBearerTokenProvider).IsNotNull();
        await Assert.That(pool.EffectiveConnectionOptions.OAuthBearerConfig).IsNull();
        await Assert.That(pool.EffectiveConnectionOptions.SaslMechanism).IsEqualTo(SaslMechanism.OAuthBearer);
    }

    [Test]
    public async Task Constructor_OAuthBearerTokenProvider_PreservesCustomProvider()
    {
        OAuthBearerConfig config = CreateOAuthBearerConfig();
        Func<CancellationToken, ValueTask<OAuthBearerToken>> tokenProvider =
            _ => new ValueTask<OAuthBearerToken>(CreateOAuthBearerToken());
        var options = new ConnectionOptions
        {
            SaslMechanism = SaslMechanism.OAuthBearer,
            OAuthBearerConfig = config,
            OAuthBearerTokenProvider = tokenProvider
        };

        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: options,
            loggerFactory: null,
            connectionsPerBroker: 3);

        await Assert.That(pool.HasSharedOAuthBearerTokenProvider).IsFalse();
        await Assert.That(pool.EffectiveConnectionOptions).IsSameReferenceAs(options);
        await Assert.That((object?)pool.EffectiveConnectionOptions.OAuthBearerTokenProvider).IsSameReferenceAs(tokenProvider);
        await Assert.That(pool.EffectiveConnectionOptions.OAuthBearerConfig).IsSameReferenceAs(config);
    }

    [Test]
    public async Task Constructor_OAuthBearerToken_PreservesStaticToken()
    {
        OAuthBearerConfig config = CreateOAuthBearerConfig();
        OAuthBearerToken token = CreateOAuthBearerToken();
        var options = new ConnectionOptions
        {
            SaslMechanism = SaslMechanism.OAuthBearer,
            OAuthBearerConfig = config,
            OAuthBearerToken = token
        };

        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: options,
            loggerFactory: null,
            connectionsPerBroker: 3);

        await Assert.That(pool.HasSharedOAuthBearerTokenProvider).IsFalse();
        await Assert.That(pool.EffectiveConnectionOptions).IsSameReferenceAs(options);
        await Assert.That(pool.EffectiveConnectionOptions.OAuthBearerToken).IsSameReferenceAs(token);
        await Assert.That(pool.EffectiveConnectionOptions.OAuthBearerConfig).IsSameReferenceAs(config);
    }

    [Test]
    public async Task DisposeAsync_ConcurrentCalls_DoesNotThrow()
    {
        var pool = new ConnectionPool("test-client");

        // Launch many concurrent disposal calls to exercise the atomic guard
        int threadCount = Math.Max(2, Environment.ProcessorCount);
        var tasks = new Task[threadCount];
        using var barrier = new Barrier(tasks.Length);

        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                barrier.SignalAndWait();
                await pool.DisposeAsync();
            });
        }

        // All concurrent disposals should complete without throwing
        await Task.WhenAll(tasks);
    }

    [Test]
    public async Task ShrinkConnectionGroupAsync_DisposedPool_ThrowsObjectDisposedException()
    {
        var pool = new ConnectionPool("test-client");
        await pool.DisposeAsync();

        Func<Task> act = () => pool.ShrinkConnectionGroupAsync(1, 1).AsTask();

        await Assert.That(act).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task ShrinkConnectionGroupAsync_NewCountLessThanOne_ThrowsArgumentOutOfRange()
    {
        await using var pool = new ConnectionPool("test-client");

        Func<Task> act = () => pool.ShrinkConnectionGroupAsync(1, 0).AsTask();

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ShrinkConnectionGroupAsync_NoConnectionGroup_ReturnsNull()
    {
        await using var pool = new ConnectionPool("test-client");
        pool.RegisterBroker(1, "localhost", 9092);

        // No connection group exists yet — shrink should be a no-op
        IKafkaConnection? result = await pool.ShrinkConnectionGroupAsync(1, 1);

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task ShrinkConnectionGroupAsync_AlreadyAtOrBelowTarget_ReturnsNull()
    {
        await using var pool = new ConnectionPool("test-client", connectionsPerBroker: 2);
        pool.RegisterBroker(1, "localhost", 9092);

        // No group created — shrink to 3 (above any possible group size) is a no-op
        IKafkaConnection? result = await pool.ShrinkConnectionGroupAsync(1, 3);

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task ShrinkConnectionGroupAsync_RecordsExactStatusTransition()
    {
        long statusTimestamp = 100;
        var created = new List<TestIdleConnection>();
        await using var pool = new ConnectionPool(
            clientId: "status-test",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 3,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                var connection = new TestIdleConnection(brokerId, host, port);
                created.Add(connection);
                return ValueTask.FromResult<IKafkaConnection>(connection);
            },
            statusTimestampProvider: () => Volatile.Read(ref statusTimestamp));
        pool.RegisterBroker(1, "localhost", 9092);
        _ = await pool.GetConnectionAsync(1);
        created[^1].LastSuccessfulRequestTimestampMs = 99;
        long stateChangeBeforeShrink = GetBrokerStateChangeTimestamp(pool, 1);
        Volatile.Write(ref statusTimestamp, 101);

        IKafkaConnection? removed = await pool.ShrinkConnectionGroupAsync(1, 2);

        await Assert.That(removed).IsNotNull();
        await Assert.That(GetBrokerStateChangeTimestamp(pool, 1)).IsEqualTo(101);
        await Assert.That(GetBrokerStateChangeTimestamp(pool, 1)).IsGreaterThan(stateChangeBeforeShrink);
        await Assert.That(GetBrokerSuccessfulRequestTimestamp(pool, 1)).IsEqualTo(99);
        await removed!.DisposeAsync();
    }

    [Test]
    public async Task ConnectionOptions_ConnectionsMaxIdleMs_DefaultsToNineMinutes()
    {
        var options = new ConnectionOptions();

        await Assert.That(options.ConnectionsMaxIdleMs).IsEqualTo(ConnectionOptions.DefaultConnectionsMaxIdleMs);
    }

    [Test]
    public async Task ConnectionOptions_ConnectionsMaxIdleMs_RejectsValuesBelowDisabled()
    {
        await Assert.That(() => new ConnectionOptions { ConnectionsMaxIdleMs = -2 })
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ConnectionOptions_ToConnectionsMaxIdleMs_MapsInfiniteTimeSpanToDisabled()
    {
        int value = ConnectionOptions.ToConnectionsMaxIdleMs(Timeout.InfiniteTimeSpan, "idle");

        await Assert.That(value).IsEqualTo(-1);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Timeout(30_000)]
    public async Task IdleReaper_FirstConnection_StartsBackgroundReaper(
        int connectionsPerBroker,
        CancellationToken cancellationToken)
    {
        var disposalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions { ConnectionsMaxIdleMs = 1 },
            connectionsPerBroker: connectionsPerBroker,
            connectionFactory: (brokerId, host, port, _, _) => ValueTask.FromResult<IKafkaConnection>(
                new TestIdleConnection(brokerId, host, port) { DisposalStarted = disposalStarted }));
        pool.RegisterBroker(1, "localhost", 9092);

        await pool.GetConnectionAsync(1, cancellationToken);

        // Nothing else disposes the connection while the pool is open.
        await disposalStarted.Task.WaitAsync(cancellationToken);
    }

    [Test]
    public async Task ReapIdleConnectionsAsync_Disabled_DoesNotDisposeIdleConnection()
    {
        var connection = new TestIdleConnection(1, "localhost", 9092);
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions { ConnectionsMaxIdleMs = -1 },
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => new ValueTask<IKafkaConnection>(connection));

        await using (pool)
        {
            pool.RegisterBroker(1, "localhost", 9092);

            await pool.GetConnectionAsync(1);
            connection.LastUsedTimestampMs = StaleIdleTimestamp();
            int reaped = await pool.ReapIdleConnectionsAsync();

            await Assert.That(reaped).IsEqualTo(0);
            await Assert.That(connection.DisposeCount).IsEqualTo(0);
            await Assert.That(connection.IsConnected).IsTrue();
        }
    }

    [Test]
    public async Task ReapIdleConnectionsAsync_IdleSingleConnection_DisposesAndRecreates()
    {
        long statusTimestamp = 100;
        var created = new List<TestIdleConnection>();
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions { ConnectionsMaxIdleMs = IdleThresholdMs },
            connectionsPerBroker: 1,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                var connection = new TestIdleConnection(brokerId, host, port);
                created.Add(connection);
                return new ValueTask<IKafkaConnection>(connection);
            },
            statusTimestampProvider: () => Volatile.Read(ref statusTimestamp));

        await using (pool)
        {
            pool.RegisterBroker(1, "localhost", 9092);

            IKafkaConnection first = await pool.GetConnectionAsync(1);
            created[0].LastSuccessfulRequestTimestampMs = 99;
            long stateChangeBeforeReap = GetBrokerStateChangeTimestamp(pool, 1);
            Volatile.Write(ref statusTimestamp, 101);
            created[0].LastUsedTimestampMs = StaleIdleTimestamp();
            int reaped = await pool.ReapIdleConnectionsAsync();
            long stateChangeAfterReap = GetBrokerStateChangeTimestamp(pool, 1);
            IKafkaConnection second = await pool.GetConnectionAsync(1);

            await Assert.That(reaped).IsEqualTo(1);
            await Assert.That(created.Count).IsEqualTo(2);
            await Assert.That(created[0].DisposeCount).IsEqualTo(1);
            await Assert.That(first).IsNotSameReferenceAs(second);
            await Assert.That(stateChangeAfterReap).IsGreaterThan(stateChangeBeforeReap);
            await Assert.That(GetBrokerSuccessfulRequestTimestamp(pool, 1)).IsEqualTo(99);

            ConnectionReapDiagnostic diagnostic = pool.GetConnectionReapDiagnosticsSnapshot().Single();
            await Assert.That(diagnostic.BrokerId).IsEqualTo(1);
            await Assert.That(diagnostic.ConnectionIndex).IsEqualTo(0);
            await Assert.That(diagnostic.IsBootstrapConnection).IsFalse();
            await Assert.That(diagnostic.IdleDurationMs).IsGreaterThanOrEqualTo(IdleThresholdMs);
        }
    }

    [Test]
    public async Task ReapIdleConnectionsAsync_BootstrapDiagnostic_IsExplicitlyIdentified()
    {
        var connection = new TestIdleConnection(-1, "bootstrap", 9092);
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions { ConnectionsMaxIdleMs = IdleThresholdMs },
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => new ValueTask<IKafkaConnection>(connection));

        await using (pool)
        {
            await pool.GetConnectionAsync("bootstrap", 9092);
            connection.LastUsedTimestampMs = StaleIdleTimestamp();

            int reaped = await pool.ReapIdleConnectionsAsync();

            await Assert.That(reaped).IsEqualTo(1);
            ConnectionReapDiagnostic diagnostic = pool.GetConnectionReapDiagnosticsSnapshot().Single();
            await Assert.That(diagnostic.BrokerId).IsEqualTo(-1);
            await Assert.That(diagnostic.IsBootstrapConnection).IsTrue();
        }
    }

    [Test]
    public async Task ReapIdleConnectionsAsync_ControllerEndpoint_RecordsStateChange()
    {
        long statusTimestamp = 100;
        var connection = new TestIdleConnection(-1, "controller-a", 19093)
        {
            LastSuccessfulRequestTimestampMs = 99
        };
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions { ConnectionsMaxIdleMs = IdleThresholdMs },
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => new ValueTask<IKafkaConnection>(connection),
            statusTimestampProvider: () => Volatile.Read(ref statusTimestamp));

        await using (pool)
        {
            _ = await pool.GetConnectionAsync("controller-a", 19093);
            connection.LastUsedTimestampMs = StaleIdleTimestamp();
            Volatile.Write(ref statusTimestamp, 101);

            int reaped = await pool.ReapIdleConnectionsAsync();
            BrokerConnectionStatus status = ((IConnectionPoolStatusSource)pool).GetEndpointConnectionStatus(
                [new ConnectionStatusEndpoint(2, "controller-a", 19093)]).Single();

            await Assert.That(reaped).IsEqualTo(1);
            await Assert.That(status.State).IsEqualTo(BrokerConnectionState.Disconnected);
            await Assert.That(status.ConnectionCount).IsEqualTo(0);
            await Assert.That(GetEndpointStateChangeTimestamp(pool, "controller-a", 19093))
                .IsGreaterThanOrEqualTo(101);
            await Assert.That(GetEndpointSuccessfulRequestTimestamp(pool, "controller-a", 19093)).IsEqualTo(99);
        }
    }

    [Test]
    public async Task ReapIdleConnectionsAsync_ActiveLease_DrainsBeforeDisposal()
    {
        var connection = new TestIdleConnection(1, "localhost", 9092);
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions { ConnectionsMaxIdleMs = IdleThresholdMs },
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => new ValueTask<IKafkaConnection>(connection));

        await using (pool)
        {
            pool.RegisterBroker(1, "localhost", 9092);
            await pool.GetConnectionAsync(1);
            connection.LastUsedTimestampMs = StaleIdleTimestamp();
            await Assert.That(KafkaConnectionLease.TryAcquire(connection, out KafkaConnectionLease lease)).IsTrue();

            Task<int> reapTask = pool.ReapIdleConnectionsAsync().AsTask();
            await Assert.That(SpinWait.SpinUntil(
                () => connection.RetirementState == 1,
                TimeSpan.FromSeconds(5))).IsTrue();
            await Assert.That(connection.DisposeCount).IsEqualTo(0);

            lease.Dispose();
            int reaped = await reapTask;

            await Assert.That(reaped).IsEqualTo(1);
            await Assert.That(connection.DisposeCount).IsEqualTo(1);
            await Assert.That(connection.RetirementState).IsEqualTo(2);
        }
    }

    [Test]
    public async Task ReapIdleConnectionsAsync_RequestWinsRecheck_RestoresConnection()
    {
        var connection = new TestIdleConnection(1, "localhost", 9092);
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions { ConnectionsMaxIdleMs = IdleThresholdMs },
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => new ValueTask<IKafkaConnection>(connection));

        await using (pool)
        {
            pool.RegisterBroker(1, "localhost", 9092);
            IKafkaConnection first = await pool.GetConnectionAsync(1);
            connection.LastUsedTimestampMs = StaleIdleTimestamp();
            int pendingReads = 0;
            connection.PendingRequestCountProvider = () =>
                Interlocked.Increment(ref pendingReads) == 1 ? 0 : 1;

            int reaped = await pool.ReapIdleConnectionsAsync();
            IKafkaConnection second = await pool.GetConnectionAsync(1);

            await Assert.That(reaped).IsEqualTo(0);
            await Assert.That(second).IsSameReferenceAs(first);
            await Assert.That(connection.DisposeCount).IsEqualTo(0);
            await Assert.That(connection.RetirementState).IsEqualTo(0);
        }
    }

    [Test]
    public async Task ReapIdleConnectionsAsync_DrainTimeout_DoesNotBlockPoolDisposal()
    {
        var connection = new TestIdleConnection(1, "localhost", 9092);
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions { ConnectionsMaxIdleMs = IdleThresholdMs },
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => new ValueTask<IKafkaConnection>(connection),
            idleReapDrainTimeout: TimeSpan.FromMilliseconds(20));

        pool.RegisterBroker(1, "localhost", 9092);
        await pool.GetConnectionAsync(1);
        connection.LastUsedTimestampMs = StaleIdleTimestamp();
        await Assert.That(KafkaConnectionLease.TryAcquire(connection, out KafkaConnectionLease lease)).IsTrue();

        int reaped = await pool.ReapIdleConnectionsAsync();
        await pool.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));

        await Assert.That(reaped).IsEqualTo(1);
        await Assert.That(connection.DisposeCount).IsEqualTo(0);

        lease.Dispose();
        await Assert.That(SpinWait.SpinUntil(
            () => connection.DisposeCount == 1,
            TimeSpan.FromSeconds(5))).IsTrue();
    }

    [Test]
    public async Task ConnectionReapDiagnostics_RetainsMostRecent256Events()
    {
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1);

        await using (pool)
        {
            MethodInfo recordDiagnostic = typeof(ConnectionPool).GetMethod(
                "RecordConnectionReapDiagnostic",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            for (int i = 0; i < 513; i++)
            {
                recordDiagnostic.Invoke(pool, [i, 0, 1_000L + i]);
            }

            List<ConnectionReapDiagnostic> diagnostics = pool.GetConnectionReapDiagnosticsSnapshot();

            await Assert.That(diagnostics.Count).IsEqualTo(256);
            await Assert.That(diagnostics[0].BrokerId).IsEqualTo(257);
            await Assert.That(diagnostics[^1].BrokerId).IsEqualTo(512);
        }
    }

    [Test]
    public async Task ReapIdleConnectionsAsync_PendingRequest_DoesNotDisposeConnection()
    {
        var connection = new TestIdleConnection(1, "localhost", 9092)
        {
            PendingRequestCount = 1
        };
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions { ConnectionsMaxIdleMs = IdleThresholdMs },
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => new ValueTask<IKafkaConnection>(connection));

        await using (pool)
        {
            pool.RegisterBroker(1, "localhost", 9092);

            await pool.GetConnectionAsync(1);
            connection.LastUsedTimestampMs = StaleIdleTimestamp();
            int reapedWithPendingRequest = await pool.ReapIdleConnectionsAsync();
            connection.PendingRequestCount = 0;
            int reapedAfterRequestCompletes = await pool.ReapIdleConnectionsAsync();

            await Assert.That(reapedWithPendingRequest).IsEqualTo(0);
            await Assert.That(reapedAfterRequestCompletes).IsEqualTo(1);
            await Assert.That(connection.DisposeCount).IsEqualTo(1);
        }
    }

    [Test]
    public async Task ReapIdleConnectionsAsync_Group_DoesNotDisposeOwnerAttachedConnections()
    {
        var created = new TestIdleConnection[2];
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions { ConnectionsMaxIdleMs = IdleThresholdMs },
            connectionsPerBroker: 2,
            connectionFactory: (brokerId, host, port, index, _) =>
            {
                var connection = new TestIdleConnection(brokerId, host, port);
                created[index] = connection;
                return new ValueTask<IKafkaConnection>(connection);
            });

        await using (pool)
        {
            pool.RegisterBroker(1, "localhost", 9092);
            await Assert.That(pool.TryRetainConnectionGroupIndex(1, 0)).IsTrue();
            await Assert.That(pool.TryRetainConnectionGroupIndex(1, 0)).IsTrue();

            try
            {
                await pool.GetConnectionAsync(1);
                created[0].LastUsedTimestampMs = StaleIdleTimestamp();
                created[1].LastUsedTimestampMs = StaleIdleTimestamp();
                int reaped = await pool.ReapIdleConnectionsAsync();

                await Assert.That(reaped).IsEqualTo(1);
                await Assert.That(created[0].DisposeCount).IsEqualTo(0);
                await Assert.That(created[1].DisposeCount).IsEqualTo(1);

                pool.ReleaseConnectionGroupIndex(1, 0);
                int reapedWithOneOwner = await pool.ReapIdleConnectionsAsync();
                await Assert.That(reapedWithOneOwner).IsEqualTo(0);
            }
            finally
            {
                pool.ReleaseConnectionGroupIndex(1, 0);
            }

            int reapedAfterRelease = await pool.ReapIdleConnectionsAsync();
            await Assert.That(reapedAfterRelease).IsEqualTo(1);
            await Assert.That(created[0].DisposeCount).IsEqualTo(1);
        }
    }

    [Test]
    public async Task TryRetainConnectionGroupIndex_DisposedPool_ReturnsFalse()
    {
        var pool = new ConnectionPool("test-client");
        await pool.DisposeAsync();

        await Assert.That(pool.TryRetainConnectionGroupIndex(1, 0)).IsFalse();
    }

    [Test]
    public async Task ReapIdleConnectionsAsync_UnownedGroup_ReapsIdleConnection()
    {
        var created = new TestIdleConnection[2];
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions { ConnectionsMaxIdleMs = IdleThresholdMs },
            connectionsPerBroker: 2,
            connectionFactory: (brokerId, host, port, index, _) =>
            {
                var connection = new TestIdleConnection(brokerId, host, port)
                {
                    PendingRequestCount = index == 0 ? 1 : 0
                };
                created[index] = connection;
                return new ValueTask<IKafkaConnection>(connection);
            });

        await using (pool)
        {
            pool.RegisterBroker(1, "localhost", 9092);

            await pool.GetConnectionAsync(1);
            created[0].LastUsedTimestampMs = StaleIdleTimestamp();
            created[1].LastUsedTimestampMs = StaleIdleTimestamp();
            int reaped = await pool.ReapIdleConnectionsAsync();

            await Assert.That(reaped).IsEqualTo(1);
            await Assert.That(created[0].DisposeCount).IsEqualTo(0);
            await Assert.That(created[1].DisposeCount).IsEqualTo(1);
            BrokerConnectionStatus status = ((IConnectionPoolStatusSource)pool).GetBrokerConnectionStatus().Single();
            await Assert.That(status.ConnectionCount).IsEqualTo(1);
            await Assert.That(status.ConnectedConnectionCount).IsEqualTo(1);
        }
    }

    [Test]
    public async Task GetConnectionByIndexAsync_AfterAdaptiveScaleUp_UsesScaledGroup()
    {
        const int ScaledCount = 3;
        int captureScaledConnections = 0;
        var scaledConnections = new IKafkaConnection?[ScaledCount];
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (brokerId, host, port, index, _) =>
            {
                IKafkaConnection connection = CreateConnectedConnection(brokerId, host, port);
                if (Volatile.Read(ref captureScaledConnections) != 0)
                {
                    scaledConnections[index] = connection;
                }

                return new ValueTask<IKafkaConnection>(connection);
            });

        await using (pool)
        {
            pool.RegisterBroker(1, "localhost", 9092);

            IKafkaConnection originalSingleConnection = await pool.GetConnectionAsync(1);
            Volatile.Write(ref captureScaledConnections, 1);
            int actualScaledCount = await pool.ScaleConnectionGroupAsync(1, newCount: ScaledCount);
            Volatile.Write(ref captureScaledConnections, 0);

            IKafkaConnection connection0 = await pool.GetConnectionByIndexAsync(1, index: 0);
            IKafkaConnection connection1 = await pool.GetConnectionByIndexAsync(1, index: 1);
            IKafkaConnection connection2 = await pool.GetConnectionByIndexAsync(1, index: 2);

            await Assert.That(actualScaledCount).IsEqualTo(ScaledCount);
            await Assert.That(connection0).IsSameReferenceAs(scaledConnections[0]);
            await Assert.That(connection1).IsSameReferenceAs(scaledConnections[1]);
            await Assert.That(connection2).IsSameReferenceAs(scaledConnections[2]);
            await Assert.That(connection0).IsNotSameReferenceAs(originalSingleConnection);

            BrokerConnectionStatus status = ((IConnectionPoolStatusSource)pool).GetBrokerConnectionStatus().Single();
            await Assert.That(status.ConnectionCount).IsEqualTo(ScaledCount + 1);
            await Assert.That(status.ConnectedConnectionCount).IsEqualTo(ScaledCount + 1);
        }
    }

    [Test]
    public async Task CreateConnectionGroup_AfterConnectionFailure_WaitsForReconnectBackoff()
    {
        const int ConnectionsPerBroker = 2;
        int attempts = 0;
        var observedBackoff = new TaskCompletionSource<TimeSpan>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        long timestamp = 0;
        var options = new ConnectionOptions
        {
            ConnectionTimeout = TimeSpan.FromSeconds(30),
            ReconnectBackoff = TimeSpan.FromMilliseconds(40),
            ReconnectBackoffMax = TimeSpan.FromMilliseconds(40)
        };

        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: options,
            connectionsPerBroker: ConnectionsPerBroker,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                if (Interlocked.Increment(ref attempts) <= ConnectionsPerBroker)
                {
                    return new ValueTask<IKafkaConnection>(Task.FromException<IKafkaConnection>(
                        new InvalidOperationException("broker down")));
                }

                return new ValueTask<IKafkaConnection>(CreateConnectedConnection(brokerId, host, port));
            },
            randomDouble: static () => 0.5,
            reconnectBackoffDelay: (delay, _) =>
            {
                observedBackoff.TrySetResult(delay);
                Interlocked.Add(ref timestamp, (long)(delay.TotalSeconds * Stopwatch.Frequency));
                return ValueTask.CompletedTask;
            },
            timestampProvider: () => Volatile.Read(ref timestamp));

        await using (pool)
        {
            pool.RegisterBroker(1, "localhost", 9092);

            Func<Task> firstAttempt = () => pool.GetConnectionAsync(1).AsTask();
            await Assert.That(firstAttempt).Throws<InvalidOperationException>();

            IKafkaConnection connection = await pool.GetConnectionAsync(1);
            TimeSpan backoff = await observedBackoff.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.That(connection.IsConnected).IsTrue();
            await Assert.That(backoff).IsEqualTo(options.ReconnectBackoff);
            await Assert.That(attempts).IsEqualTo(4);
        }
    }

    [Test]
    [Arguments(0.0, 80.0)]
    [Arguments(0.5, 100.0)]
    [Arguments(0.999999, 119.99996)]
    public async Task CalculateReconnectBackoffDelay_UsesSymmetricTwentyPercentJitter(
        double randomValue,
        double expectedMilliseconds)
    {
        await using ConnectionPool pool = CreateReconnectBackoffPool(
            reconnectBackoffMs: 100,
            reconnectBackoffMaxMs: 1000,
            randomValue);

        TimeSpan delay = pool.CalculateReconnectBackoffDelay(failureCount: 1);

        await Assert.That(delay.TotalMilliseconds).IsEqualTo(expectedMilliseconds).Within(0.001);
    }

    [Test]
    [Arguments(0.0, 98.4)]
    [Arguments(0.5, 123.0)]
    [Arguments(0.999999, 147.5999508)]
    public async Task CalculateReconnectBackoffDelay_FixedBackoffAppliesJitter(
        double randomValue,
        double expectedMilliseconds)
    {
        await using ConnectionPool pool = CreateReconnectBackoffPool(
            reconnectBackoffMs: 123,
            reconnectBackoffMaxMs: 123,
            randomValue);

        TimeSpan delay = pool.CalculateReconnectBackoffDelay(failureCount: 10);

        await Assert.That(delay.TotalMilliseconds).IsEqualTo(expectedMilliseconds).Within(0.001);
    }

    [Test]
    public async Task CalculateReconnectBackoffDelay_DefaultsGrowExponentiallyToMaximum()
    {
        await using ConnectionPool pool = CreateReconnectBackoffPool(
            reconnectBackoffMs: 50,
            reconnectBackoffMaxMs: 1000,
            randomValue: 0.5);

        TimeSpan[] delays = Enumerable.Range(1, 7)
            .Select(pool.CalculateReconnectBackoffDelay)
            .ToArray();

        await Assert.That(delays).IsEquivalentTo(new[]
        {
            TimeSpan.FromMilliseconds(50),
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(400),
            TimeSpan.FromMilliseconds(800),
            TimeSpan.FromMilliseconds(1000),
            TimeSpan.FromMilliseconds(1000)
        });
    }

    [Test]
    public async Task CalculateReconnectBackoffDelay_CapsBaseBeforeJitter()
    {
        await using ConnectionPool pool = CreateReconnectBackoffPool(
            reconnectBackoffMs: 100,
            reconnectBackoffMaxMs: 150,
            randomValue: 0.999999);

        TimeSpan delay = pool.CalculateReconnectBackoffDelay(failureCount: 2);

        await Assert.That(delay.TotalMilliseconds).IsEqualTo(179.99994).Within(0.001);
    }

    [Test]
    [Arguments(0, 0.0, 80.0)]
    [Arguments(0, 0.5, 100.0)]
    [Arguments(0, 0.999999, 119.99996)]
    [Arguments(1, 0.0, 160.0)]
    [Arguments(1, 0.5, 200.0)]
    [Arguments(1, 0.999999, 239.99992)]
    [Arguments(6, 0.0, 800.0)]
    [Arguments(6, 0.999999, 1000.0)]
    public async Task CalculateConnectionSetupTimeout_UsesSymmetricTwentyPercentJitter(
        int failureCount,
        double randomValue,
        double expectedMilliseconds)
    {
        await using ConnectionPool pool = CreateConnectionSetupTimeoutPool(randomValue: randomValue);

        TimeSpan timeout = pool.CalculateConnectionSetupTimeout(failureCount);

        await Assert.That(timeout.TotalMilliseconds).IsEqualTo(expectedMilliseconds).Within(0.001);
    }

    [Test]
    public async Task ConnectionSetupTimeout_FirstAttemptAppliesJitter()
    {
        var observedTimeouts = new List<TimeSpan>();
        await using ConnectionPool pool = CreateConnectionSetupTimeoutPool(
            randomValue: 0,
            connectionFactory: static (_, _, _, _, _) => throw new InvalidOperationException("broker down"),
            timeoutObserver: observedTimeouts.Add);

        Func<Task> connect = () => pool.GetConnectionAsync("broker-a", 9092).AsTask();

        await Assert.That(connect).Throws<InvalidOperationException>();
        await Assert.That(observedTimeouts).IsEquivalentTo(
            [TimeSpan.FromMilliseconds(80)]);
    }

    [Test]
    public async Task ConnectionSetupTimeout_GroupFailureAdvancesOncePerRound()
    {
        var observedTimeouts = new ConcurrentQueue<TimeSpan>();
        await using ConnectionPool pool = CreateConnectionSetupTimeoutPool(
            randomValue: 0.5,
            connectionFactory: static (_, _, _, _, _) => throw new InvalidOperationException("broker down"),
            timeoutObserver: observedTimeouts.Enqueue,
            connectionsPerBroker: 3);
        pool.RegisterBroker(1, "broker-a", 9092);

        for (int round = 0; round < 2; round++)
        {
            Func<Task> connect = () => pool.GetConnectionAsync(1).AsTask();
            await Assert.That(connect).Throws<InvalidOperationException>();
        }

        await Assert.That(observedTimeouts).IsEquivalentTo(new[]
        {
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(200)
        });
    }

    [Test]
    [Timeout(5_000)]
    public async Task ConnectionSetupTimeout_GroupRoundBoundsReconnectGateWait(
        CancellationToken cancellationToken)
    {
        int attempts = 0;
        var options = new ConnectionOptions
        {
            ConnectionTimeout = TimeSpan.FromMilliseconds(20),
            ConnectionTimeoutMax = TimeSpan.FromMilliseconds(20),
            ReconnectBackoff = TimeSpan.Zero,
            ReconnectBackoffMax = TimeSpan.Zero
        };
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: options,
            connectionsPerBroker: 3,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new InvalidOperationException("broker down");
                }

                return ValueTask.FromResult(CreateConnectedConnection(brokerId, host, port));
            });

        pool.RegisterBroker(1, "broker-a", 9092);
        Func<Task> establishReconnectState = () => pool.GetConnectionAsync(1).AsTask();
        await Assert.That(establishReconnectState).Throws<InvalidOperationException>();
        SemaphoreSlim attemptGate = await AssertSingleReconnectBackoffGate(pool);
        await attemptGate.WaitAsync(cancellationToken);
        try
        {
            Func<Task> createGroup = () => pool.GetConnectionAsync(1, cancellationToken).AsTask();
            KafkaException? exception = await Assert.That(createGroup).Throws<KafkaException>();

            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
            await Assert.That(attempts).IsEqualTo(3);
        }
        finally
        {
            attemptGate.Release();
        }
    }

    [Test]
    public async Task CalculateConnectionSetupTimeout_GrowsExponentiallyAndCapsAtMaximum()
    {
        await using ConnectionPool pool = CreateConnectionSetupTimeoutPool(randomValue: 0.5);

        TimeSpan[] timeouts = Enumerable.Range(0, 7)
            .Select(pool.CalculateConnectionSetupTimeout)
            .ToArray();

        await Assert.That(timeouts).IsEquivalentTo(new[]
        {
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(400),
            TimeSpan.FromMilliseconds(800),
            TimeSpan.FromMilliseconds(1000),
            TimeSpan.FromMilliseconds(1000),
            TimeSpan.FromMilliseconds(1000)
        });
    }

    [Test]
    [Timeout(5_000)]
    public async Task ConnectionSetupTimeout_CancelsStalledAttemptAtEffectiveDeadline(
        CancellationToken cancellationToken)
    {
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromMilliseconds(20),
                // Both deadlines are real-time timers. Keep the overall operation deadline far
                // beyond the setup deadline so a descheduled thread cannot let it win.
                ConnectionTimeoutMax = TimeSpan.FromSeconds(30),
                ReconnectBackoff = TimeSpan.Zero,
                ReconnectBackoffMax = TimeSpan.Zero
            },
            connectionsPerBroker: 1,
            connectionFactory: async (_, _, _, _, cancellationToken) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("unreachable");
            },
            randomDouble: static () => 0.5);

        Func<Task> connect = () => pool.GetConnectionAsync("broker-a", 9092, cancellationToken).AsTask();

        await Assert.That(connect).Throws<KafkaException>()
            .WithMessageContaining("Connection setup timeout after 20ms");
    }

    [Test]
    public async Task ConnectionLockTimeout_IsReportedAsRequestTimeout()
    {
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromMilliseconds(20)
            });
        using var connectionLock = new SemaphoreSlim(0, 1);
        MethodInfo waitForLock = typeof(ConnectionPool).GetMethod(
            "WaitForConnectionLockAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        KafkaException? exception = await Assert.That(() =>
                ((ValueTask)waitForLock.Invoke(pool, [connectionLock, CancellationToken.None])!).AsTask())
            .Throws<KafkaException>();

        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
    }

    [Test]
    public async Task ConnectionLockTimeout_UsesConfiguredMaximum()
    {
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromMilliseconds(10),
                ConnectionTimeoutMax = TimeSpan.FromMilliseconds(40)
            });
        using var connectionLock = new SemaphoreSlim(0, 1);
        MethodInfo waitForLock = typeof(ConnectionPool).GetMethod(
            "WaitForConnectionLockAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        await Assert.That(() =>
                ((ValueTask)waitForLock.Invoke(pool, [connectionLock, CancellationToken.None])!).AsTask())
            .Throws<KafkaException>()
            .WithMessageContaining("Timed out after 40ms");
    }

    [Test]
    public async Task ConnectionLockWait_CallerCancellationRemainsOperationCanceled()
    {
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromMilliseconds(100)
            });
        using var connectionLock = new SemaphoreSlim(0, 1);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        MethodInfo waitForLock = typeof(ConnectionPool).GetMethod(
            "WaitForConnectionLockAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        await Assert.That(() =>
                ((ValueTask)waitForLock.Invoke(pool, [connectionLock, cancellation.Token])!).AsTask())
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task ConnectionSetupTimeout_GroupHardStopsFactoryThatIgnoresCancellation()
    {
        var releaseFactory = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromMilliseconds(20),
                ConnectionTimeoutMax = TimeSpan.FromMilliseconds(20),
                ReconnectBackoff = TimeSpan.Zero,
                ReconnectBackoffMax = TimeSpan.Zero
            },
            connectionsPerBroker: 2,
            connectionFactory: async (brokerId, host, port, _, _) =>
            {
                await releaseFactory.Task;
                return CreateConnectedConnection(brokerId, host, port);
            },
            randomDouble: static () => 0.5);
        pool.RegisterBroker(1, "broker-a", 9092);

        try
        {
            Func<Task> connect = () => pool.GetConnectionAsync(1).AsTask();

            await Assert.That(connect).Throws<KafkaException>()
                .WithMessageContaining("Connection setup timeout after 20ms");
        }
        finally
        {
            releaseFactory.TrySetResult();
        }
    }

    [Test]
    public async Task ConnectionSetupTimeout_OverallDeadlineIncludesReconnectBackoff()
    {
        var releaseFactory = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var observedBackoff = new TaskCompletionSource<TimeSpan>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBackoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        long timestamp = 0;
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromMilliseconds(20),
                ConnectionTimeoutMax = TimeSpan.FromMilliseconds(20),
                ReconnectBackoff = TimeSpan.FromMilliseconds(80),
                ReconnectBackoffMax = TimeSpan.FromMilliseconds(80)
            },
            connectionsPerBroker: 1,
            connectionFactory: async (brokerId, host, port, _, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 2)
                {
                    return CreateConnectedConnection(brokerId, host, port);
                }

                await releaseFactory.Task;
                return CreateConnectedConnection(brokerId, host, port);
            },
            randomDouble: static () => 0.5,
            reconnectBackoffDelay: async (delay, cancellationToken) =>
            {
                observedBackoff.TrySetResult(delay);
                await releaseBackoff.Task.WaitAsync(cancellationToken);
                Interlocked.Add(ref timestamp, (long)(delay.TotalSeconds * Stopwatch.Frequency));
            },
            timestampProvider: () => Volatile.Read(ref timestamp));

        try
        {
            // The 20 ms deadlines are real-time timers. A descheduled test thread can let the
            // operation deadline expire before the first attempt reaches the factory, which
            // records no failure, so retry until the factory has run and recorded one.
            while (Volatile.Read(ref attempts) == 0)
            {
                Func<Task> firstAttempt = () => pool.GetConnectionAsync("broker-a", 9092).AsTask();
                KafkaException? firstFailure = await Assert.That(firstAttempt).Throws<KafkaException>();
                await Assert.That(firstFailure!.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
            }

            await Assert.That(attempts).IsEqualTo(1);

            // The backoff hook never releases on its own, so only the overall deadline can end
            // a later attempt. That deadline can also expire before the attempt reaches the
            // backoff, so retry until one attempt has entered the hook. Every attempt must time
            // out without another factory call. The hook signals on entry, before its attempt can
            // complete, so the attempt that ends the loop is the one that reached the backoff.
            KafkaException? backoffFailure = null;
            while (!observedBackoff.Task.IsCompleted)
            {
                Func<Task> laterAttempt = () => pool.GetConnectionAsync("broker-a", 9092).AsTask();
                backoffFailure = await Assert.That(laterAttempt).Throws<KafkaException>();

                await Assert.That(backoffFailure!.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
                await Assert.That(attempts).IsEqualTo(1);
            }

            await Assert.That(backoffFailure!.Message).Contains("Connection operation timeout after 20ms");
            await Assert.That(await observedBackoff.Task).IsEqualTo(TimeSpan.FromMilliseconds(80));
        }
        finally
        {
            releaseBackoff.TrySetResult();
            releaseFactory.TrySetResult();
        }
    }

    [Test]
    public async Task ConnectionSetupTimeout_LateSuccessIsNeverPublished()
    {
        var releaseFirstFactory = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var lateConnectionDisposed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        IKafkaConnection lateConnection = CreateConnectedConnection(-1, "broker-a", 9092);
        lateConnection.DisposeAsync().Returns(_ =>
        {
            lateConnectionDisposed.TrySetResult();
            return ValueTask.CompletedTask;
        });
        IKafkaConnection freshConnection = CreateConnectedConnection(-1, "broker-a", 9092);
        int attempts = 0;

        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromMilliseconds(20),
                // Keep the overall operation deadline distinct so this test exercises
                // disposal of a connection that completes after the per-attempt timeout.
                ConnectionTimeoutMax = TimeSpan.FromSeconds(1),
                ReconnectBackoff = TimeSpan.Zero,
                ReconnectBackoffMax = TimeSpan.Zero
            },
            connectionsPerBroker: 1,
            connectionFactory: async (_, _, _, _, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    await releaseFirstFactory.Task;
                    return lateConnection;
                }

                return freshConnection;
            },
            randomDouble: static () => 0.5);

        Func<Task> firstAttempt = () => pool.GetConnectionAsync("broker-a", 9092).AsTask();
        await Assert.That(firstAttempt).Throws<KafkaException>()
            .WithMessageContaining("Connection setup timeout after 20ms");

        releaseFirstFactory.TrySetResult();
        await lateConnectionDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        IKafkaConnection acquired = await pool.GetConnectionAsync("broker-a", 9092);

        await Assert.That(acquired).IsSameReferenceAs(freshConnection);
        await Assert.That(attempts).IsEqualTo(2);
    }

    [Test]
    public async Task DisposeAsync_WaitsForLateConnectionSetupDisposal()
    {
        var releaseFactory = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IKafkaConnection lateConnection = CreateConnectedConnection(-1, "broker-a", 9092);
        lateConnection.DisposeAsync().Returns(_ =>
        {
            disposalStarted.TrySetResult();
            return new ValueTask(releaseDisposal.Task);
        });
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromMilliseconds(20),
                ConnectionTimeoutMax = TimeSpan.FromSeconds(1),
                ReconnectBackoff = TimeSpan.Zero,
                ReconnectBackoffMax = TimeSpan.Zero
            },
            connectionsPerBroker: 1,
            connectionFactory: async (_, _, _, _, _) =>
            {
                await releaseFactory.Task;
                return lateConnection;
            },
            randomDouble: static () => 0.5);

        Func<Task> connect = () => pool.GetConnectionAsync("broker-a", 9092).AsTask();
        await Assert.That(connect).Throws<KafkaException>()
            .WithMessageContaining("Connection setup timeout after 20ms");

        Task disposeTask = pool.DisposeAsync().AsTask();
        await Assert.That(disposeTask.IsCompleted).IsFalse();

        releaseFactory.TrySetResult();
        await disposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(disposeTask.IsCompleted).IsFalse();

        releaseDisposal.TrySetResult();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task DisposeAsync_CancelsAnUncancellableCallersConnectionSetup()
    {
        // Admin and metadata callers pass CancellationToken.None. Disposal must still end their
        // setup promptly instead of leaving them parked until the setup timeout.
        var factoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromSeconds(30),
                ConnectionTimeoutMax = TimeSpan.FromSeconds(60),
                ReconnectBackoff = TimeSpan.Zero,
                ReconnectBackoffMax = TimeSpan.Zero
            },
            connectionsPerBroker: 1,
            connectionFactory: async (_, _, _, _, cancellationToken) =>
            {
                factoryEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("unreachable");
            },
            randomDouble: static () => 0.5);

        Task<IKafkaConnection> connect = pool.GetConnectionAsync("broker-a", 9092, CancellationToken.None).AsTask();
        await factoryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await pool.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(async () => await connect.WaitAsync(TimeSpan.FromSeconds(5)))
            .Throws<ObjectDisposedException>();
    }

    // When the operation deadline and the setup deadline expire together, WaitAsync can fault
    // before the operation token's cancellation reaches the setup's own linked token; disposing
    // that token then unregistered it. A factory that honours cancellation ran on forever, and
    // pool disposal waited for it.
    [Test]
    [Timeout(60_000)]
    public async Task ConnectionSetupTimeout_AbandonedSetupIsCancelled_SoDisposalDoesNotWaitForIt(
        CancellationToken cancellationToken)
    {
        var setupTimeout = TimeSpan.FromMilliseconds(30);
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = setupTimeout,
                ConnectionTimeoutMax = setupTimeout,
                ReconnectBackoff = TimeSpan.Zero,
                ReconnectBackoffMax = TimeSpan.Zero
            },
            connectionsPerBroker: 1,
            connectionFactory: async (_, _, _, _, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException("unreachable");
            },
            randomDouble: static () => 0.5);

        for (int attempt = 0; attempt < 100; attempt++)
        {
            try
            {
                await pool.GetConnectionAsync("broker-a", 9092, cancellationToken);
            }
            catch (KafkaException)
            {
                // Setup or operation timeout, both expected.
            }
        }

        await pool.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
    }

    // Group setup (creation, scale-up, slot replacement) must end on pool disposal like the
    // single-connection path, not leave an uncancellable caller parked until the setup timeout.
    [Test]
    [Arguments(GroupSetupPath.Create)]
    [Arguments(GroupSetupPath.ScaleUp)]
    [Arguments(GroupSetupPath.ReplaceSlot)]
    public async Task DisposeAsync_CancelsAnUncancellableCallersConnectionGroupSetup(GroupSetupPath path)
    {
        var factoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool blockSetups = path != GroupSetupPath.ReplaceSlot;
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromSeconds(30),
                ConnectionTimeoutMax = TimeSpan.FromSeconds(60),
                ReconnectBackoff = TimeSpan.Zero,
                ReconnectBackoffMax = TimeSpan.Zero
            },
            connectionsPerBroker: path == GroupSetupPath.ScaleUp ? 1 : 2,
            connectionFactory: async (brokerId, host, port, _, cancellationToken) =>
            {
                if (!Volatile.Read(ref blockSetups))
                {
                    return CreateConnectedConnection(brokerId, host, port);
                }

                // A black-holed handshake: the setup only ends when its token is cancelled.
                factoryEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("unreachable");
            },
            randomDouble: static () => 0.5);
        pool.RegisterBroker(0, "broker-a", 9092);

        Task connect;
        switch (path)
        {
            case GroupSetupPath.Create:
                connect = pool.GetConnectionAsync(0, CancellationToken.None).AsTask();
                break;
            case GroupSetupPath.ScaleUp:
                connect = pool.ScaleConnectionGroupAsync(0, 2, CancellationToken.None).AsTask();
                break;
            default:
                IKafkaConnection stale = await pool.GetConnectionByIndexAsync(0, 1, CancellationToken.None);
                stale.IsConnected.Returns(false);
                Volatile.Write(ref blockSetups, true);
                connect = pool.GetConnectionByIndexAsync(0, 1, CancellationToken.None).AsTask();
                break;
        }

        await factoryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await pool.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(async () => await connect.WaitAsync(TimeSpan.FromSeconds(5)))
            .Throws<ObjectDisposedException>();
    }

    public enum GroupSetupPath
    {
        Create,
        ScaleUp,
        ReplaceSlot
    }

    [Test]
    public async Task DisposeAsync_DuringSetup_DisposesTheLateConnectionInsteadOfPublishingIt()
    {
        var factoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateConnectionDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IKafkaConnection lateConnection = CreateConnectedConnection(-1, "broker-a", 9092);
        lateConnection.DisposeAsync().Returns(_ =>
        {
            lateConnectionDisposed.TrySetResult();
            return ValueTask.CompletedTask;
        });
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromSeconds(30),
                ConnectionTimeoutMax = TimeSpan.FromSeconds(60),
                ReconnectBackoff = TimeSpan.Zero,
                ReconnectBackoffMax = TimeSpan.Zero
            },
            connectionsPerBroker: 1,
            connectionFactory: async (_, _, _, _, _) =>
            {
                // A factory that ignores cancellation and finishes after the pool is gone.
                factoryEntered.TrySetResult();
                await releaseFactory.Task;
                return lateConnection;
            },
            randomDouble: static () => 0.5);

        Task<IKafkaConnection> connect = pool.GetConnectionAsync("broker-a", 9092, CancellationToken.None).AsTask();
        await factoryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await pool.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        releaseFactory.TrySetResult();

        await Assert.That(async () => await connect.WaitAsync(TimeSpan.FromSeconds(5)))
            .Throws<ObjectDisposedException>();
        await lateConnectionDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task ConnectionSetupTimeout_SuccessResetsFailureProgression()
    {
        int attempts = 0;
        var observedTimeouts = new List<TimeSpan>();
        await using ConnectionPool pool = CreateConnectionSetupTimeoutPool(
            randomValue: 0.5,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new InvalidOperationException("broker down");
                }

                return new ValueTask<IKafkaConnection>(CreateConnectedConnection(brokerId, host, port));
            },
            timeoutObserver: observedTimeouts.Add);
        pool.RegisterBroker(1, "broker-a", 9092);

        Func<Task> firstAttempt = () => pool.GetConnectionAsync(1).AsTask();
        await Assert.That(firstAttempt).Throws<InvalidOperationException>();
        await pool.GetConnectionAsync(1);
        await pool.RemoveConnectionAsync(1);
        await pool.GetConnectionAsync(1);

        await Assert.That(observedTimeouts).IsEquivalentTo(new[]
        {
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(100)
        });
    }

    [Test]
    public async Task ConnectionSetupTimeout_FailureStateIsIsolatedByEndpoint()
    {
        var observedTimeouts = new List<TimeSpan>();
        await using ConnectionPool pool = CreateConnectionSetupTimeoutPool(
            randomValue: 0.5,
            connectionFactory: (_, _, _, _, _) => throw new InvalidOperationException("broker down"),
            timeoutObserver: observedTimeouts.Add);

        for (int i = 0; i < 2; i++)
        {
            Func<Task> failA = () => pool.GetConnectionAsync("broker-a", 9092).AsTask();
            await Assert.That(failA).Throws<InvalidOperationException>();
        }

        Func<Task> failB = () => pool.GetConnectionAsync("broker-b", 9092).AsTask();
        await Assert.That(failB).Throws<InvalidOperationException>();
        Func<Task> failAAgain = () => pool.GetConnectionAsync("broker-a", 9092).AsTask();
        await Assert.That(failAAgain).Throws<InvalidOperationException>();

        await Assert.That(observedTimeouts).IsEquivalentTo(new[]
        {
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(400)
        });
    }

    [Test]
    public async Task ConnectionSetupTimeout_FailureStateIsIsolatedByBrokerAtSharedEndpoint()
    {
        var observedTimeouts = new List<TimeSpan>();
        await using ConnectionPool pool = CreateConnectionSetupTimeoutPool(
            randomValue: 0.5,
            connectionFactory: (_, _, _, _, _) => throw new InvalidOperationException("broker down"),
            timeoutObserver: observedTimeouts.Add);
        pool.RegisterBroker(1, "shared-endpoint", 9092);
        pool.RegisterBroker(2, "shared-endpoint", 9092);

        for (int i = 0; i < 2; i++)
        {
            Func<Task> failBrokerOne = () => pool.GetConnectionAsync(1).AsTask();
            await Assert.That(failBrokerOne).Throws<InvalidOperationException>();
        }

        Func<Task> failBrokerTwo = () => pool.GetConnectionAsync(2).AsTask();
        await Assert.That(failBrokerTwo).Throws<InvalidOperationException>();
        Func<Task> failBrokerOneAgain = () => pool.GetConnectionAsync(1).AsTask();
        await Assert.That(failBrokerOneAgain).Throws<InvalidOperationException>();

        await Assert.That(observedTimeouts).IsEquivalentTo(new[]
        {
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(400)
        });
    }

    [Test]
    public async Task ConnectionSetupTimeout_GroupBackoffLongerThanRoundStillAttempts()
    {
        const int ConnectionsPerBroker = 2;
        int attempts = 0;
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromMilliseconds(20),
                ConnectionTimeoutMax = TimeSpan.FromSeconds(30),
                ReconnectBackoff = TimeSpan.FromMilliseconds(100),
                ReconnectBackoffMax = TimeSpan.FromMilliseconds(100)
            },
            ConnectionsPerBroker,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                if (Interlocked.Increment(ref attempts) <= ConnectionsPerBroker)
                {
                    throw new InvalidOperationException("broker down");
                }

                return ValueTask.FromResult(CreateConnectedConnection(brokerId, host, port));
            },
            randomDouble: static () => 0.5);
        pool.RegisterBroker(1, "broker-a", 9092);

        Func<Task> firstRound = () => pool.GetConnectionAsync(1).AsTask();
        await Assert.That(firstRound).Throws<InvalidOperationException>();

        IKafkaConnection connection = await pool.GetConnectionAsync(1);

        await Assert.That(connection.IsConnected).IsTrue();
        await Assert.That(attempts).IsEqualTo(4);
    }

    [Test]
    public async Task ConnectionSetupTimeout_ScaleBackoffLongerThanRoundStillAttempts()
    {
        const int InitialConnections = 2;
        int scaling = 0;
        int scaleAttempts = 0;
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromMilliseconds(20),
                ConnectionTimeoutMax = TimeSpan.FromSeconds(30),
                ReconnectBackoff = TimeSpan.FromMilliseconds(100),
                ReconnectBackoffMax = TimeSpan.FromMilliseconds(100)
            },
            connectionsPerBroker: InitialConnections,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                if (Volatile.Read(ref scaling) != 0
                    && Interlocked.Increment(ref scaleAttempts) <= InitialConnections)
                {
                    throw new InvalidOperationException("broker down");
                }

                return ValueTask.FromResult(CreateConnectedConnection(brokerId, host, port));
            },
            randomDouble: static () => 0.5);
        pool.RegisterBroker(1, "broker-a", 9092);
        _ = await pool.GetConnectionAsync(1);
        Volatile.Write(ref scaling, 1);

        Func<Task> firstRound = () => pool.ScaleConnectionGroupAsync(1, newCount: 4).AsTask();
        await Assert.That(firstRound).Throws<InvalidOperationException>();

        int count = await pool.ScaleConnectionGroupAsync(1, newCount: 4);

        await Assert.That(count).IsEqualTo(4);
        await Assert.That(scaleAttempts).IsEqualTo(4);
    }

    [Test]
    public async Task ReconnectBackoff_FailureStateIsIsolatedByBrokerAtSharedEndpoint()
    {
        var observedBackoffs = new List<TimeSpan>();
        long timestamp = 0;
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromSeconds(1),
                ReconnectBackoff = TimeSpan.FromMilliseconds(100),
                ReconnectBackoffMax = TimeSpan.FromMilliseconds(100)
            },
            connectionsPerBroker: 1,
            connectionFactory: static (_, _, _, _, _) => throw new InvalidOperationException("broker down"),
            randomDouble: static () => 0.5,
            reconnectBackoffDelay: (delay, _) =>
            {
                observedBackoffs.Add(delay);
                Interlocked.Add(ref timestamp, (long)(delay.TotalSeconds * Stopwatch.Frequency));
                return ValueTask.CompletedTask;
            },
            timestampProvider: () => Volatile.Read(ref timestamp));
        pool.RegisterBroker(1, "shared-endpoint", 9092);
        pool.RegisterBroker(2, "shared-endpoint", 9092);

        Func<Task> failBrokerOne = () => pool.GetConnectionAsync(1).AsTask();
        await Assert.That(failBrokerOne).Throws<InvalidOperationException>();
        Func<Task> failBrokerTwo = () => pool.GetConnectionAsync(2).AsTask();
        await Assert.That(failBrokerTwo).Throws<InvalidOperationException>();

        await Assert.That(observedBackoffs).IsEmpty();

        await Assert.That(failBrokerOne).Throws<InvalidOperationException>();
        await Assert.That(observedBackoffs).IsEquivalentTo([TimeSpan.FromMilliseconds(100)]);
    }

    [Test]
    public async Task ConnectionSetupTimeout_BrokerEndpointChangeDropsOldState()
    {
        var observedTimeouts = new List<TimeSpan>();
        await using ConnectionPool pool = CreateConnectionSetupTimeoutPool(
            randomValue: 0.5,
            connectionFactory: (_, _, _, _, _) => throw new InvalidOperationException("broker down"),
            timeoutObserver: observedTimeouts.Add);
        pool.RegisterBroker(1, "broker-a", 9092);

        for (int i = 0; i < 2; i++)
        {
            Func<Task> fail = () => pool.GetConnectionAsync(1).AsTask();
            await Assert.That(fail).Throws<InvalidOperationException>();
        }

        SemaphoreSlim oldReconnectGate = await AssertSingleReconnectBackoffGate(pool);
        pool.RegisterBroker(1, "broker-b", 9092);
        await Assert.That(() => oldReconnectGate.Wait(0)).Throws<ObjectDisposedException>();
        Func<Task> failAfterMove = () => pool.GetConnectionAsync(1).AsTask();
        await Assert.That(failAfterMove).Throws<InvalidOperationException>();

        await Assert.That(observedTimeouts).IsEquivalentTo(new[]
        {
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(100)
        });
        await Assert.That(GetConnectionSetupTimeoutStateCount(pool)).IsEqualTo(1);
    }

    [Test]
    public async Task ConnectionSetupTimeout_CallerCancellationDoesNotAdvanceFailures()
    {
        int attempts = 0;
        using var cancellation = new CancellationTokenSource();
        var observedTimeouts = new List<TimeSpan>();
        await using ConnectionPool pool = CreateConnectionSetupTimeoutPool(
            randomValue: 0.5,
            connectionFactory: async (brokerId, host, port, _, cancellationToken) =>
            {
                int attempt = Interlocked.Increment(ref attempts);
                if (attempt == 1)
                {
                    // Cancel while the factory owns execution so the setup timeout cannot win on a stalled runner.
                    cancellation.Cancel();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }

                if (attempt == 2)
                {
                    throw new InvalidOperationException("broker down");
                }

                return CreateConnectedConnection(brokerId, host, port);
            },
            timeoutObserver: observedTimeouts.Add);
        pool.RegisterBroker(1, "broker-a", 9092);

        Task<IKafkaConnection> canceledAttempt = pool.GetConnectionAsync(1, cancellation.Token).AsTask();
        await Assert.That(async () => await canceledAttempt).Throws<OperationCanceledException>();
        Func<Task> failedAttempt = () => pool.GetConnectionAsync(1).AsTask();
        await Assert.That(failedAttempt).Throws<InvalidOperationException>();
        await pool.GetConnectionAsync(1);

        await Assert.That(observedTimeouts).IsEquivalentTo(new[]
        {
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(200)
        });
    }

    [Test]
    public async Task ConnectionSetupTimeout_ConcurrentFailuresAdvanceAtomically()
    {
        var observedTimeouts = new List<TimeSpan>();
        object observerLock = new object();
        await using ConnectionPool pool = CreateConnectionSetupTimeoutPool(
            randomValue: 0.5,
            connectionFactory: (_, _, _, _, _) => throw new InvalidOperationException("broker down"),
            timeoutObserver: timeout =>
            {
                lock (observerLock)
                {
                    observedTimeouts.Add(timeout);
                }
            });

        Task<IKafkaConnection>[] attempts = Enumerable.Range(0, 4)
            .Select(_ => pool.GetConnectionAsync("broker-a", 9092).AsTask())
            .ToArray();
        await Assert.That(async () => await Task.WhenAll(attempts)).Throws<InvalidOperationException>();

        await Assert.That(observedTimeouts).IsEquivalentTo(new[]
        {
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(400),
            TimeSpan.FromMilliseconds(800)
        });
    }

    [Test]
    public async Task ConnectionSetupTimeout_DisconnectedGroupAdvancesOncePerRound()
    {
        var observedTimeouts = new ConcurrentQueue<TimeSpan>();
        await using ConnectionPool pool = CreateConnectionSetupTimeoutPool(
            randomValue: 0.5,
            connectionFactory: static (brokerId, host, port, _, _) =>
            {
                IKafkaConnection connection = CreateConnectedConnection(brokerId, host, port);
                connection.IsConnected.Returns(false);
                return new ValueTask<IKafkaConnection>(connection);
            },
            timeoutObserver: observedTimeouts.Enqueue,
            connectionsPerBroker: 2);
        pool.RegisterBroker(1, "broker-a", 9092);

        for (int round = 0; round < 2; round++)
        {
            Func<Task> connect = () => pool.GetConnectionAsync(1).AsTask();
            KafkaException? exception = await Assert.That(connect).Throws<KafkaException>();
            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.NetworkException);
        }

        await Assert.That(observedTimeouts).IsEquivalentTo(new[]
        {
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(200)
        });
    }

    [Test]
    public async Task ReplaceConnectionInGroup_DisconnectedReplacementPreservesSetupBackoff()
    {
        const int ConnectionsPerBroker = 2;
        var observedTimeouts = new ConcurrentQueue<TimeSpan>();
        int initialConnectionsRemaining = ConnectionsPerBroker;
        int replacementAttempts = 0;
        var options = new ConnectionOptions
        {
            ConnectionTimeout = TimeSpan.FromMilliseconds(100),
            ConnectionTimeoutMax = TimeSpan.FromMilliseconds(400),
            ReconnectBackoff = TimeSpan.Zero,
            ReconnectBackoffMax = TimeSpan.Zero
        };

        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: options,
            connectionsPerBroker: ConnectionsPerBroker,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                IKafkaConnection connection = CreateConnectedConnection(brokerId, host, port);
                if (Interlocked.Decrement(ref initialConnectionsRemaining) < 0
                    && Interlocked.Increment(ref replacementAttempts) == 1)
                {
                    connection.IsConnected.Returns(false);
                }

                return new ValueTask<IKafkaConnection>(connection);
            },
            randomDouble: static () => 0.5,
            connectionSetupTimeoutObserver: observedTimeouts.Enqueue);

        await using (pool)
        {
            pool.RegisterBroker(1, "localhost", 9092);

            await pool.GetConnectionAsync(1);
            IKafkaConnection oldConnection = await pool.GetConnectionByIndexAsync(1, 0);
            oldConnection.IsConnected.Returns(false);

            Func<Task> failedReplacement = () => pool.GetConnectionByIndexAsync(1, 0).AsTask();
            KafkaException? exception = await Assert.That(failedReplacement).Throws<KafkaException>();
            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.NetworkException);

            IKafkaConnection replacement = await pool.GetConnectionByIndexAsync(1, 0);
            await Assert.That(replacement.IsConnected).IsTrue();
        }

        await Assert.That(observedTimeouts).IsEquivalentTo(new[]
        {
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(200)
        });
    }

    [Test]
    public async Task ReplaceConnectionInGroup_ReconnectBackoffRespectsOverallDeadline()
    {
        const int ConnectionsPerBroker = 2;
        int initialCreationDone = 0;
        int replacementAttempts = 0;
        var options = new ConnectionOptions
        {
            ConnectionTimeout = TimeSpan.FromMilliseconds(100),
            ReconnectBackoff = TimeSpan.FromMilliseconds(200),
            ReconnectBackoffMax = TimeSpan.FromMilliseconds(200)
        };

        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: options,
            connectionsPerBroker: ConnectionsPerBroker,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                if (Volatile.Read(ref initialCreationDone) != 0
                    && Interlocked.Increment(ref replacementAttempts) == 1)
                {
                    return new ValueTask<IKafkaConnection>(Task.FromException<IKafkaConnection>(
                        new InvalidOperationException("broker down")));
                }

                return new ValueTask<IKafkaConnection>(CreateConnectedConnection(brokerId, host, port));
            },
            randomDouble: static () => 0.5,
            // Keep the backoff pending even if the test thread is descheduled past 200ms.
            timestampProvider: static () => 0);

        await using (pool)
        {
            pool.RegisterBroker(1, "localhost", 9092);

            await pool.GetConnectionAsync(1);
            Volatile.Write(ref initialCreationDone, 1);

            IKafkaConnection oldConnection = await pool.GetConnectionByIndexAsync(1, 0);
            oldConnection.IsConnected.Returns(false);

            Func<Task> failedReplacement = () => pool.GetConnectionByIndexAsync(1, 0).AsTask();
            await Assert.That(failedReplacement).Throws<InvalidOperationException>();

            Func<Task> replacement = () => pool.GetConnectionByIndexAsync(1, 0).AsTask();
            await Assert.That(replacement).Throws<KafkaException>()
                .WithMessageContaining("Connection operation timeout after 100ms");
            await Assert.That(replacementAttempts).IsEqualTo(1);
        }
    }

    [Test]
    public async Task ReplaceConnectionInGroup_ScaleLockWaitIsBoundedAndDisposesReplacement()
    {
        var created = new List<IKafkaConnection>();
        var options = new ConnectionOptions
        {
            ConnectionTimeout = TimeSpan.FromMilliseconds(20),
            ConnectionTimeoutMax = TimeSpan.FromMilliseconds(20),
            ReconnectBackoff = TimeSpan.Zero,
            ReconnectBackoffMax = TimeSpan.Zero
        };
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: options,
            connectionsPerBroker: 2,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                IKafkaConnection connection = CreateConnectedConnection(brokerId, host, port);
                created.Add(connection);
                return new ValueTask<IKafkaConnection>(connection);
            });

        await using (pool)
        {
            pool.RegisterBroker(1, "localhost", 9092);
            await pool.GetConnectionAsync(1);
            await Assert.That(created).Count().IsEqualTo(2);
            created[0].IsConnected.Returns(false);
            await Assert.That(created[0].IsConnected).IsFalse();

            var scaleLock = (SemaphoreSlim)typeof(ConnectionPool).GetField(
                "_scaleLock",
                BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pool)!;
            await scaleLock.WaitAsync();
            await Assert.That(scaleLock.CurrentCount).IsEqualTo(0);
            try
            {
                Func<Task> replaceConnection = () => pool.GetConnectionByIndexAsync(1, 0).AsTask();
                KafkaException? exception = await Assert.That(replaceConnection).Throws<KafkaException>();

                await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
            }
            finally
            {
                scaleLock.Release();
            }

            await Assert.That(created).Count().IsEqualTo(3);
            await created[2].Received(1).DisposeAsync();
        }
    }

    [Test]
    public async Task GetConnectionAsync_AfterReconnectBackoffReset_DisposesAttemptGate()
    {
        int attempts = 0;
        var options = new ConnectionOptions
        {
            ReconnectBackoff = TimeSpan.FromMilliseconds(1),
            ReconnectBackoffMax = TimeSpan.FromMilliseconds(1)
        };
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: options,
            connectionsPerBroker: 2,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                if (Interlocked.Increment(ref attempts) <= 2)
                {
                    return new ValueTask<IKafkaConnection>(Task.FromException<IKafkaConnection>(
                        new InvalidOperationException("broker down")));
                }

                return new ValueTask<IKafkaConnection>(CreateConnectedConnection(brokerId, host, port));
            });

        await using (pool)
        {
            pool.RegisterBroker(1, "localhost", 9092);

            Func<Task> firstAttempt = () => pool.GetConnectionAsync(1).AsTask();
            await Assert.That(firstAttempt).Throws<InvalidOperationException>();
            SemaphoreSlim gate = await AssertSingleReconnectBackoffGate(pool);

            IKafkaConnection connection = await pool.GetConnectionAsync(1);

            await Assert.That(connection.IsConnected).IsTrue();
            await Assert.That(() => gate.Wait(0)).Throws<ObjectDisposedException>();
        }
    }

    [Test]
    public async Task CloseAllAsync_DisposesReconnectBackoffAttemptGates()
    {
        var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 2,
            connectionFactory: (_, _, _, _, _) => new ValueTask<IKafkaConnection>(Task.FromException<IKafkaConnection>(
                new InvalidOperationException("broker down"))));

        await using (pool)
        {
            pool.RegisterBroker(1, "localhost", 9092);

            Func<Task> failedConnection = () => pool.GetConnectionAsync(1).AsTask();
            await Assert.That(failedConnection).Throws<InvalidOperationException>();
            SemaphoreSlim gate = await AssertSingleReconnectBackoffGate(pool);

            await pool.CloseAllAsync();

            await Assert.That(() => gate.Wait(0)).Throws<ObjectDisposedException>();
        }
    }

    [Test]
    public async Task CloseAllAsync_ClearsConnectionSetupFailureState()
    {
        ConnectionPool pool = CreateConnectionSetupTimeoutPool(
            randomValue: 0.5,
            connectionFactory: (_, _, _, _, _) => throw new InvalidOperationException("broker down"));
        await using (pool)
        {
            Func<Task> failedConnection = () => pool.GetConnectionAsync("broker-a", 9092).AsTask();
            await Assert.That(failedConnection).Throws<InvalidOperationException>();
            await Assert.That(GetConnectionSetupTimeoutStateCount(pool)).IsEqualTo(1);

            await pool.CloseAllAsync();

            await Assert.That(GetConnectionSetupTimeoutStateCount(pool)).IsEqualTo(0);
        }
    }

    [Test]
    public async Task RetireRebootstrapConnection_SharedWithKnownBroker_BrokerIdLeaseOpensFreshConnection()
    {
        var created = new List<TestIdleConnection>();
        await using var pool = new ConnectionPool(
            clientId: "rebootstrap-retire-test",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                var connection = new TestIdleConnection(brokerId, host, port);
                created.Add(connection);
                return ValueTask.FromResult<IKafkaConnection>(connection);
            });
        pool.RegisterBroker(7, "broker-a", 9092);

        IKafkaConnection rejected = await pool.GetConnectionAsync(7);
        await Assert.That(await pool.GetConnectionAsync("broker-a", 9092)).IsSameReferenceAs(rejected);
        ((TestIdleConnection)rejected).PendingRequestCount = 1;

        ((IMetadataClusterIdentityPool)pool).RetireRebootstrapConnection("broker-a", 9092, rejected);

        // The in-flight request keeps the retiring connection connected while it drains;
        // broker-ID callers must not keep receiving it.
        await Assert.That(rejected.IsConnected).IsTrue();
        IKafkaConnection replacement = await pool.GetConnectionAsync(7);
        await Assert.That(replacement).IsNotSameReferenceAs(rejected);
        await Assert.That(created.Count).IsEqualTo(2);

        ((TestIdleConnection)rejected).PendingRequestCount = 0;
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task RetireConnection_ConnectedConnection_NextAcquisitionOpensFreshConnection(
        int connectionsPerBroker)
    {
        var created = new List<TestIdleConnection>();
        await using var pool = new ConnectionPool(
            clientId: "request-timeout-retire-test",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: connectionsPerBroker,
            connectionFactory: (brokerId, host, port, _, _) =>
            {
                var connection = new TestIdleConnection(brokerId, host, port);
                created.Add(connection);
                return ValueTask.FromResult<IKafkaConnection>(connection);
            });
        pool.RegisterBroker(7, "broker-a", 9092);

        IKafkaConnection timedOut = await pool.GetConnectionByIndexAsync(7, 0);
        int createdBeforeRetirement = created.Count;
        ((TestIdleConnection)timedOut).PendingRequestCount = 1;

        ((IConnectionRetirementPool)pool).RetireConnection(7, timedOut);

        // A silently dead socket still reports connected, and another client's in-flight
        // request keeps the retiring connection open; routing must stop returning it anyway.
        await Assert.That(timedOut.IsConnected).IsTrue();
        IKafkaConnection replacement = await pool.GetConnectionByIndexAsync(7, 0);
        await Assert.That(replacement).IsNotSameReferenceAs(timedOut);
        await Assert.That(created.Count).IsEqualTo(createdBeforeRetirement + 1);

        // Retiring a connection the pool no longer routes to leaves the replacement alone.
        ((IConnectionRetirementPool)pool).RetireConnection(7, timedOut);
        await Assert.That(await pool.GetConnectionByIndexAsync(7, 0)).IsSameReferenceAs(replacement);

        ((TestIdleConnection)timedOut).PendingRequestCount = 0;
    }

    private static OAuthBearerConfig CreateOAuthBearerConfig()
    {
        return new()
        {
            TokenEndpointUrl = "https://auth.example.invalid/token",
            ClientId = "client",
            ClientSecret = "secret"
        };
    }

    private static ConnectionPool CreateReconnectBackoffPool(
        int reconnectBackoffMs,
        int reconnectBackoffMaxMs,
        double randomValue)
    {
        return new(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ReconnectBackoff = TimeSpan.FromMilliseconds(reconnectBackoffMs),
                ReconnectBackoffMax = TimeSpan.FromMilliseconds(reconnectBackoffMaxMs)
            },
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => throw new InvalidOperationException("Connection not expected"),
            randomDouble: () => randomValue);
    }

    private static ConnectionPool CreateConnectionSetupTimeoutPool(
        double randomValue,
        Func<int, string, int, int, CancellationToken, ValueTask<IKafkaConnection>>? connectionFactory = null,
        Action<TimeSpan>? timeoutObserver = null,
        int connectionsPerBroker = 1)
    {
        return new(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromMilliseconds(100),
                ConnectionTimeoutMax = TimeSpan.FromMilliseconds(1000),
                ReconnectBackoff = TimeSpan.Zero,
                ReconnectBackoffMax = TimeSpan.Zero
            },
            connectionsPerBroker,
            connectionFactory: connectionFactory
                ?? ((_, _, _, _, _) => throw new InvalidOperationException("Connection not expected")),
            randomDouble: () => randomValue,
            connectionSetupTimeoutObserver: timeoutObserver);
    }

    private static OAuthBearerToken CreateOAuthBearerToken()
    {
        return new()
        {
            TokenValue = "token",
            PrincipalName = "principal",
            Expiration = DateTimeOffset.UtcNow.AddHours(1)
        };
    }

    private static long GetBrokerStateChangeTimestamp(ConnectionPool pool, int brokerId)
    {
        return GetBrokerRuntimeTimestamp(pool, brokerId, "LastStateChangeTimestampMs");
    }

    private static long GetBrokerSuccessfulRequestTimestamp(ConnectionPool pool, int brokerId)
    {
        return GetBrokerRuntimeTimestamp(pool, brokerId, "LastSuccessfulRequestTimestampMs");
    }

    private static long GetBrokerRuntimeTimestamp(
        ConnectionPool pool,
        int brokerId,
        string propertyName)
    {
        FieldInfo statesField = typeof(ConnectionPool).GetField(
            "_brokerConnectionRuntimeStates",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Connection runtime-state field was not found.");
        object states = statesField.GetValue(pool)
            ?? throw new InvalidOperationException("Connection runtime-state dictionary was null.");
        PropertyInfo indexer = states.GetType().GetProperty("Item")
            ?? throw new InvalidOperationException("Connection runtime-state indexer was not found.");
        object state = indexer.GetValue(states, [brokerId])
            ?? throw new InvalidOperationException($"Connection runtime state for broker {brokerId} was not found.");
        PropertyInfo timestampProperty = state.GetType().GetProperty(propertyName)
            ?? throw new InvalidOperationException($"Connection runtime-state property {propertyName} was not found.");
        return (long)(timestampProperty.GetValue(state)
            ?? throw new InvalidOperationException("Connection state-change timestamp was null."));
    }

    private static long GetEndpointStateChangeTimestamp(ConnectionPool pool, string host, int port)
    {
        return GetEndpointRuntimeTimestamp(pool, host, port, "LastStateChangeTimestampMs");
    }

    private static long GetEndpointSuccessfulRequestTimestamp(ConnectionPool pool, string host, int port)
    {
        return GetEndpointRuntimeTimestamp(pool, host, port, "LastSuccessfulRequestTimestampMs");
    }

    private static long GetEndpointRuntimeTimestamp(
        ConnectionPool pool,
        string host,
        int port,
        string propertyName)
    {
        FieldInfo statesField = typeof(ConnectionPool).GetField(
            "_endpointConnectionRuntimeStates",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Endpoint runtime-state field was not found.");
        object states = statesField.GetValue(pool)
            ?? throw new InvalidOperationException("Endpoint runtime-state dictionary was null.");
        Type keyType = states.GetType().GetGenericArguments()[0];
        object key = Activator.CreateInstance(keyType, host, port)
            ?? throw new InvalidOperationException("Endpoint runtime-state key was not created.");
        PropertyInfo indexer = states.GetType().GetProperty("Item")
            ?? throw new InvalidOperationException("Endpoint runtime-state indexer was not found.");
        object state = indexer.GetValue(states, [key])
            ?? throw new InvalidOperationException($"Connection runtime state for endpoint {host}:{port} was not found.");
        PropertyInfo timestampProperty = state.GetType().GetProperty(propertyName)
            ?? throw new InvalidOperationException($"Connection runtime-state property {propertyName} was not found.");
        return (long)(timestampProperty.GetValue(state)
            ?? throw new InvalidOperationException("Connection state-change timestamp was null."));
    }

    private static MemoryPool<byte> GetSharedPipeMemoryPool(ConnectionPool pool)
    {
        FieldInfo? field = typeof(ConnectionPool).GetField(
            "_sharedPipeMemoryPool",
            BindingFlags.NonPublic | BindingFlags.Instance);

        return (MemoryPool<byte>)field!.GetValue(pool)!;
    }

    private static long StaleIdleTimestamp()
    {
        return Environment.TickCount64 - IdleThresholdMs - 1;
    }

    private static async Task<SemaphoreSlim> AssertSingleReconnectBackoffGate(ConnectionPool pool)
    {
        FieldInfo? field = typeof(ConnectionPool).GetField(
            "_reconnectBackoffs",
            BindingFlags.NonPublic | BindingFlags.Instance);
        object backoffs = field!.GetValue(pool)!;
        var values = (System.Collections.IEnumerable)backoffs.GetType().GetProperty("Values")!.GetValue(backoffs)!;
        var gates = new List<SemaphoreSlim>();

        foreach (object state in values)
        {
            FieldInfo gateField = state.GetType().GetField("AttemptGate")!;
            gates.Add((SemaphoreSlim)gateField.GetValue(state)!);
        }

        await Assert.That(gates).Count().IsEqualTo(1);
        return gates[0];
    }

    private static int GetConnectionSetupTimeoutStateCount(ConnectionPool pool)
    {
        FieldInfo? field = typeof(ConnectionPool).GetField(
            "_connectionSetupTimeouts",
            BindingFlags.NonPublic | BindingFlags.Instance);
        object states = field!.GetValue(pool)!;
        return (int)states.GetType().GetProperty("Count")!.GetValue(states)!;
    }

    private static IKafkaConnection CreateConnectedConnection(int brokerId, string host, int port)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.IsConnected.Returns(true);
        connection.BrokerId.Returns(brokerId);
        connection.Host.Returns(host);
        connection.Port.Returns(port);
        return connection;
    }

    internal sealed class TestIdleConnection(int brokerId, string host, int port) :
        IKafkaConnection,
        IIdleTrackedKafkaConnection,
        IKafkaConnectionStatusSource,
        IRetirableKafkaConnection
    {
        private int _connected = 1;
        private long _lastUsedTimestampMs = Environment.TickCount64;
        private int _pendingRequestCount;
        private int _disposeCount;
        private int _leaseCount;
        private int _retirementState;
        private long _lastSuccessfulRequestTimestampMs;
        private long _lastConnectionStateChangeTimestampMs = MonotonicClock.GetMilliseconds();

        public int BrokerId
        {
            get;
        } = brokerId;
        public string Host
        {
            get;
        } = host;
        public int Port
        {
            get;
        } = port;
        public bool IsConnected
        {
            get
            {
                IsConnectedRead?.Invoke();
                return Volatile.Read(ref _connected) != 0;
            }
        }

        public Action? IsConnectedRead
        {
            get; init;
        }

        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public int RetirementState => Volatile.Read(ref _retirementState);

        public long LastUsedTimestampMs
        {
            get
            {
                return Volatile.Read(ref _lastUsedTimestampMs);
            }
            set
            {
                Volatile.Write(ref _lastUsedTimestampMs, value);
            }
        }

        public int PendingRequestCount
        {
            get
            {
                return Volatile.Read(ref _pendingRequestCount);
            }
            set
            {
                Volatile.Write(ref _pendingRequestCount, value);
            }
        }

        public Func<int>? PendingRequestCountProvider
        {
            get; set;
        }

        public TaskCompletionSource? DisposalStarted
        {
            get; init;
        }

        public Task? DisposalRelease
        {
            get; init;
        }

        public long LastSuccessfulRequestTimestampMs
        {
            get
            {
                return Volatile.Read(ref _lastSuccessfulRequestTimestampMs);
            }
            set
            {
                Volatile.Write(ref _lastSuccessfulRequestTimestampMs, value);
            }
        }

        long IIdleTrackedKafkaConnection.LastUsedTimestampMs => LastUsedTimestampMs;

        int IIdleTrackedKafkaConnection.PendingRequestCount =>
            PendingRequestCountProvider?.Invoke() ?? PendingRequestCount;

        void IIdleTrackedKafkaConnection.Touch()
        {
            LastUsedTimestampMs = Environment.TickCount64;
        }

        long IKafkaConnectionStatusSource.LastSuccessfulRequestTimestampMs =>
            LastSuccessfulRequestTimestampMs;

        long IKafkaConnectionStatusSource.LastConnectionStateChangeTimestampMs =>
            Volatile.Read(ref _lastConnectionStateChangeTimestampMs);

        int IRetirableKafkaConnection.LeaseCount => Volatile.Read(ref _leaseCount);

        int IRetirableKafkaConnection.ActiveOperationCount => 0;

        bool IRetirableKafkaConnection.TryAcquireLease()
        {
            if (Volatile.Read(ref _retirementState) != 0)
            {
                return false;
            }

            Interlocked.Increment(ref _leaseCount);
            if (Volatile.Read(ref _retirementState) == 0)
            {
                return true;
            }

            Interlocked.Decrement(ref _leaseCount);
            return false;
        }

        void IRetirableKafkaConnection.ReleaseLease()
        {
            Interlocked.Decrement(ref _leaseCount);
        }

        void IRetirableKafkaConnection.BeginRetirement()
        {
            Volatile.Write(ref _retirementState, 1);
        }

        void IRetirableKafkaConnection.CompleteRetirement()
        {
            Volatile.Write(ref _retirementState, 2);
        }

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask<TResponse> SendAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return ValueTask.FromException<TResponse>(new NotSupportedException());
        }

        public ValueTask SendFireAndForgetAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return ValueTask.FromException(new NotSupportedException());
        }

        public Task<TResponse> SendPipelinedAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return Task.FromException<TResponse>(new NotSupportedException());
        }

        public ValueTask SendFireAndForgetWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return ValueTask.FromException(new NotSupportedException());
        }

        public Task<TResponse> SendPipelinedWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return Task.FromException<TResponse>(new NotSupportedException());
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            Volatile.Write(ref _lastConnectionStateChangeTimestampMs, MonotonicClock.GetMilliseconds());
            Volatile.Write(ref _connected, 0);
            DisposalStarted?.TrySetResult();
            return DisposalRelease is null ? ValueTask.CompletedTask : new ValueTask(DisposalRelease);
        }

        public void DisconnectAt(long timestampMs)
        {
            Volatile.Write(ref _lastConnectionStateChangeTimestampMs, timestampMs);
            Volatile.Write(ref _connected, 0);
        }
    }
}
