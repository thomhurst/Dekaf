using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol.Messages;
using Dekaf.Security.Sasl;
using Microsoft.Extensions.Logging;
using Testcontainers.Kafka;

namespace Dekaf.Tests.Integration.Security;

public sealed class ReauthKafkaContainer : SaslKafkaContainer
{
    protected override KafkaBuilder ConfigureBuilder(KafkaBuilder builder)
    {
        return base.ConfigureBuilder(builder)
            .WithEnvironment("KAFKA_LISTENER_NAME_PLAINTEXT_PLAIN_CONNECTIONS_MAX_REAUTH_MS", "3000");
    }
}

public sealed class ReauthOAuthKafkaContainer : OAuthBearerKafkaContainer
{
    protected override KafkaBuilder ConfigureBuilder(KafkaBuilder builder)
    {
        return base.ConfigureBuilder(builder)
            .WithEnvironment("KAFKA_LISTENER_NAME_PLAINTEXT_OAUTHBEARER_CONNECTIONS_MAX_REAUTH_MS", "60000");
    }
}

[Category("Authentication")]
[ClassDataSource<ReauthOAuthKafkaContainer>(Shared = SharedType.PerTestSession)]
public sealed class OAuthReauthenticationIntegrationTests(ReauthOAuthKafkaContainer kafka)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConfigProvider_ReusesCacheAndRefreshesAcrossReauthentication(
        bool forceRefresh, CancellationToken cancellationToken)
    {
        await using var tokenEndpoint = OAuthBearerAuthenticationTests.JwtBearerTokenEndpoint.Start(
            OAuthBearerKafkaContainer.CreateToken(OAuthBearerKafkaContainer.Principal));
        BootstrapServerList.Endpoint endpoint = BootstrapServerList.Parse(kafka.BootstrapServers);
        await using var connection = new KafkaConnection(endpoint.Host, endpoint.Port, options: new ConnectionOptions
        {
            SaslMechanism = SaslMechanism.OAuthBearer,
            OAuthBearerConfig = new OAuthBearerConfig
            {
                TokenEndpointUrl = tokenEndpoint.Url,
                ClientId = "reauth-client",
                ClientSecret = "reauth-secret",
                // Force refresh without sleeping or racing token expiration.
                TokenRefreshBufferSeconds = forceRefresh ? 7200 : 60
            },
            // Track completed sessions but leave the timer unarmed for deterministic manual renewal.
            SaslReauthenticationConfig = new SaslReauthenticationConfig { MinSessionLifetimeMs = long.MaxValue }
        });
        await connection.ConnectAsync(cancellationToken);
        OAuthBearerTokenProvider provider = GetPrivateField<OAuthBearerTokenProvider>(connection, "_ownedTokenProvider");
        await Assert.That(provider).IsNotNull();
        await Assert.That(tokenEndpoint.RequestCount).IsEqualTo(1);

        for (int i = 0; i < 3; i++)
        {
            // KafkaChannel rejects a second reauthentication less than one second after the first.
            // Wait past that protocol minimum, independently of token validity.
            if (i > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1100), cancellationToken);
            }

            SaslSessionState? previousSession = connection.SaslSession;
            await connection.PerformReauthenticationAsync().WaitAsync(cancellationToken);
            await Assert.That(connection.IsConnected).IsTrue();
            await Assert.That(connection.SaslSession).IsNotSameReferenceAs(previousSession);
            await Assert.That(GetPrivateField<OAuthBearerTokenProvider>(connection, "_ownedTokenProvider"))
                .IsSameReferenceAs(provider);
            await Assert.That(tokenEndpoint.RequestCount).IsEqualTo(forceRefresh ? i + 2 : 1);
            MetadataResponse metadata = await connection.SendAsync<MetadataRequest, MetadataResponse>(
                new MetadataRequest { Topics = [] }, 9, cancellationToken);
            await Assert.That(metadata.Brokers.Count).IsGreaterThan(0);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task FetchAdmissionWait_ReauthenticationDrainsResponsesBeforeHandshake(
        bool expireBudget, bool cancelFetch, CancellationToken cancellationToken)
    {
        BootstrapServerList.Endpoint endpoint = BootstrapServerList.Parse(kafka.BootstrapServers);
        await using var connection = new KafkaConnection(
            endpoint.Host, endpoint.Port, clientId: null,
            new ConnectionOptions
            {
                SaslMechanism = SaslMechanism.OAuthBearer,
                OAuthBearerTokenProvider = OAuthBearerKafkaContainer.GetTokenAsync,
                SaslReauthenticationConfig = new SaslReauthenticationConfig { MinSessionLifetimeMs = long.MaxValue },
                RequestTimeout = TimeSpan.FromSeconds(2)
            }, logger: null, ResponseBufferPool.Default, responseMemoryAdmissionsEnabled: true);
        await connection.ConnectAsync(cancellationToken);
        using var memoryPool = new FetchBufferMemoryPool(64);
        await Assert.That(memoryPool.TryReserve(64)).IsTrue();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<FetchResponse> fetch = connection.SendPipelinedAsync<FetchRequest, FetchResponse>(
            new FetchRequest { ResponseMemoryPool = memoryPool }, 16, caller.Token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        while (!connection.IsResponseAdmissionWaiting)
        {
            await Task.Delay(10, deadline.Token);
        }

        SaslSessionState? previousSession = connection.SaslSession;
        Task renewal = connection.PerformReauthenticationAsync();
        await Assert.That(renewal.IsCompleted).IsFalse();
        TaskCompletionSource drained = GetPrivateField<TaskCompletionSource>(connection, "_reauthenticationResponsesDrained");
        await Assert.That(drained).IsNotNull();
        if (cancelFetch)
        {
            await caller.CancelAsync();
            OperationCanceledException? exception = await Assert.ThrowsAsync<OperationCanceledException>(async () => await fetch);
            await Assert.That(exception!.CancellationToken).IsEqualTo(caller.Token);
            // Removing the final pending request must not release the drain while its
            // response reader still waits for local memory.
            await Assert.That(drained.Task.IsCompleted).IsFalse();
        }

        if (expireBudget)
        {
            // The renewal budget expires before a handshake is written. The current session
            // stays usable, and renewal can retry after the application releases fetch memory.
            await renewal.WaitAsync(deadline.Token);
            await Assert.That(connection.SaslSession).IsSameReferenceAs(previousSession);
        }

        await Assert.That(connection.IsConnected).IsTrue();
        if (!cancelFetch)
        {
            await Assert.That(fetch.IsCompleted).IsFalse();
        }

        memoryPool.Release(64);
        if (!cancelFetch)
        {
            FetchResponse response = await fetch.WaitAsync(deadline.Token);
            response.PooledMemoryOwner?.Dispose();
            response.ReturnToPool();
        }

        if (expireBudget)
        {
            await connection.PerformReauthenticationAsync().WaitAsync(deadline.Token);
        }
        else
        {
            await renewal.WaitAsync(deadline.Token);
        }

        await Assert.That(connection.IsConnected).IsTrue();
        await Assert.That(connection.SaslSession).IsNotSameReferenceAs(previousSession);
    }

    [Test]
    [Arguments("write lock")]
    [Arguments("pending slot")]
    [Arguments("broker throttle")]
    public async Task CancelledHandshakeBeforeWrite_PreservesSession(string wait, CancellationToken cancellationToken)
    {
        BootstrapServerList.Endpoint endpoint = BootstrapServerList.Parse(kafka.BootstrapServers);
        await using var connection = new KafkaConnection(endpoint.Host, endpoint.Port, options: new ConnectionOptions
        {
            SaslMechanism = SaslMechanism.OAuthBearer,
            OAuthBearerTokenProvider = OAuthBearerKafkaContainer.GetTokenAsync,
            SaslReauthenticationConfig = new SaslReauthenticationConfig { Enabled = false }
        });
        await connection.ConnectAsync(cancellationToken);
        using var cancelled = new CancellationTokenSource();
        SemaphoreSlim? held = null;
        int heldCount = 0;
        int heldSlots = 0;
        BrokerThrottleState throttle = GetPrivateField<BrokerThrottleState>(connection, "_brokerThrottleState");
        try
        {
            if (wait == "broker throttle")
            {
                throttle.Observe(60_000);
            }
            else if (wait == "write lock")
            {
                held = GetPrivateField<SemaphoreSlim>(connection, "_writeLock");
                while (held.Wait(0, cancellationToken))
                {
                    heldCount++;
                }
            }
            else
            {
                heldSlots = HoldPendingRequestSlots(connection);
            }

            // Control the exchange token directly so cancellation occurs while the
            // resource is held, without racing the connection's receive timeout.
            var exchange = (ValueTask<long>)typeof(KafkaConnection)
                .GetMethod("PerformSaslReauthExchangeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(connection, [cancelled.Token])!;
            await Assert.That(exchange.IsCompleted).IsFalse();
            if (heldSlots != 0)
            {
                // The held slots also hold the reauthentication response drain. Finish the
                // drain as if those requests had taken their slots just after it, so the
                // cancellation lands in the handshake's own slot wait.
                await WaitUntilAsync(
                    () => GetPrivateField<TaskCompletionSource?>(connection, "_reauthenticationResponsesDrained") is not null,
                    cancellationToken);
                GetPrivateField<TaskCompletionSource>(connection, "_reauthenticationResponsesDrained").TrySetResult();
                await WaitUntilAsync(
                    () => GetPrivateField<int>(connection, "_pendingRequestSlotWaiterCount") == 1,
                    cancellationToken);
                await Assert.That(exchange.IsCompleted).IsFalse();
            }

            await cancelled.CancelAsync();
            await Assert.That(async () => await exchange).Throws<OperationCanceledException>();
            await Assert.That(connection.IsConnected).IsTrue();
        }
        finally
        {
            if (heldCount != 0)
            {
                held!.Release(heldCount);
            }

            ReleasePendingRequestSlots(connection, heldSlots);

            typeof(BrokerThrottleState).GetField("_throttleUntilMs", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(throttle, 0L);
        }

        MetadataResponse metadata = await connection.SendAsync<MetadataRequest, MetadataResponse>(
            new MetadataRequest { Topics = [] }, 9, cancellationToken);
        await Assert.That(metadata.Brokers.Count).IsGreaterThan(0);
        await connection.PerformReauthenticationAsync().WaitAsync(cancellationToken);
        await Assert.That(connection.IsConnected).IsTrue();
    }

    private static T GetPrivateField<T>(KafkaConnection connection, string name)
    {
        return (T)typeof(KafkaConnection).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(10, cancellationToken);
        }
    }

    /// <summary>
    /// Takes every free pending-request slot, as concurrent in-flight requests would.
    /// </summary>
    private static int HoldPendingRequestSlots(KafkaConnection connection)
    {
        MethodInfo reserve = typeof(KafkaConnection).GetMethod(
            "TryReservePendingRequestSlot", BindingFlags.Instance | BindingFlags.NonPublic)!;
        int held = 0;
        while ((bool)reserve.Invoke(connection, [])!)
        {
            held++;
        }

        return held;
    }

    private static void ReleasePendingRequestSlots(KafkaConnection connection, int count)
    {
        MethodInfo release = typeof(KafkaConnection).GetMethod(
            "ReleasePendingRequestSlot", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (int i = 0; i < count; i++)
        {
            release.Invoke(connection, []);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TokenRefreshFailure_PreservesSessionAndAllowsNextRenewal(bool timeout, CancellationToken cancellationToken)
    {
        int calls = 0;
        BootstrapServerList.Endpoint endpoint = BootstrapServerList.Parse(kafka.BootstrapServers);
        await using var connection = new KafkaConnection(endpoint.Host, endpoint.Port, $"oauth-reauth-{Guid.NewGuid():N}", new ConnectionOptions
        {
            SaslMechanism = SaslMechanism.OAuthBearer,
            OAuthBearerTokenProvider = async token =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    if (timeout)
                    {
                        await Task.Delay(Timeout.Infinite, token);
                    }

                    throw new InvalidOperationException("Token provider unavailable");
                }

                return OAuthBearerKafkaContainer.CreateToken(OAuthBearerKafkaContainer.Principal);
            },
            RequestTimeout = TimeSpan.FromSeconds(3),
            SaslReauthenticationConfig = new SaslReauthenticationConfig { Enabled = false }
        });
        await connection.ConnectAsync(cancellationToken);

        // PerformReauthenticationAsync logs preparation failures and preserves the current session.
        await connection.PerformReauthenticationAsync().WaitAsync(cancellationToken);
        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(connection.IsConnected).IsTrue();
        MetadataResponse metadata = await connection.SendAsync<MetadataRequest, MetadataResponse>(
            new MetadataRequest { Topics = [] }, 9, cancellationToken);
        await Assert.That(metadata.Brokers.Count).IsGreaterThan(0);

        await connection.PerformReauthenticationAsync().WaitAsync(cancellationToken);
        await Assert.That(calls).IsEqualTo(3);
        await Assert.That(connection.IsConnected).IsTrue();
        metadata = await connection.SendAsync<MetadataRequest, MetadataResponse>(
            new MetadataRequest { Topics = [] }, 9, cancellationToken);
        await Assert.That(metadata.Brokers.Count).IsGreaterThan(0);
    }
}

[Category("Authentication")]
[ClassDataSource<ReauthKafkaContainer>(Shared = SharedType.PerTestSession)]
public sealed class SaslReauthenticationIntegrationTests(ReauthKafkaContainer kafka)
{
    [Test]
    public async Task Timer_RenewsMultipleSessionsWithoutReconnect(CancellationToken cancellationToken)
    {
        int credentialCalls = 0;
        await using KafkaConnection connection = CreateConnection(_ =>
        {
            Interlocked.Increment(ref credentialCalls);
            return ValueTask.FromResult(ValidCredentials());
        }, automatic: true);
        await connection.ConnectAsync(cancellationToken);
        var started = System.Diagnostics.Stopwatch.StartNew();
        // Cross two complete broker session lifetimes while exercising the same connection.
        while (started.Elapsed < TimeSpan.FromSeconds(7))
        {
            await ReadMetadataAsync(connection, cancellationToken);
            await Task.Delay(100, cancellationToken);
        }

        await Assert.That(Volatile.Read(ref credentialCalls)).IsGreaterThanOrEqualTo(3);
        await Assert.That(connection.IsConnected).IsTrue();
    }

    [Test]
    public async Task CredentialFailure_RetriesRenewalBeforeSessionExpiry(CancellationToken cancellationToken)
    {
        int calls = 0;
        await using KafkaConnection connection = CreateConnection(_ => Interlocked.Increment(ref calls) == 2
                ? ValueTask.FromException<SaslCredentials>(new InvalidOperationException("Secret store unavailable"))
                : ValueTask.FromResult(ValidCredentials()),
            automatic: true, requestTimeout: TimeSpan.FromMilliseconds(500));
        await connection.ConnectAsync(cancellationToken);

        // The timer fires at half of the 3 s session. Its credential lookup fails, and the retry
        // inside the remaining window must renew the session without help from a manual call.
        await TestWait.WaitForConditionAsync(() => Volatile.Read(ref calls) >= 3, TimeSpan.FromSeconds(10),
            description: "re-authentication retried after credential failure");

        // Past the original session expiry, the broker would close an unrenewed session.
        await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
        await ReadMetadataAsync(connection, cancellationToken);
        await Assert.That(connection.IsConnected).IsTrue();
    }

    [Test]
    public async Task PersistentCredentialFailure_RetiresConnectionBeforeSessionExpiry(CancellationToken cancellationToken)
    {
        int calls = 0;
        await using KafkaConnection connection = CreateConnection(_ => Interlocked.Increment(ref calls) == 1
                ? ValueTask.FromResult(ValidCredentials())
                : ValueTask.FromException<SaslCredentials>(new InvalidOperationException("Secret store unavailable")),
            automatic: true, requestTimeout: TimeSpan.FromMilliseconds(500));
        await connection.ConnectAsync(cancellationToken);
        DateTimeOffset sessionExpiry = connection.SaslSession!.SessionExpiryTime!.Value;

        // No requests are sent, so the broker never closes the expired session itself:
        // only the client retiring the connection can disconnect it.
        await TestWait.WaitForConditionAsync(() => !connection.IsConnected, TimeSpan.FromSeconds(10),
            pollIntervalMs: 20, description: "connection retired after re-authentication retries ran out");
        // Retirement must beat the session expiry, not merely happen eventually.
        await Assert.That(DateTimeOffset.UtcNow).IsLessThan(sessionExpiry);
        await Assert.That(Volatile.Read(ref calls)).IsGreaterThanOrEqualTo(3);
    }

    [Test]
    public async Task ConcurrentTraffic_DuringCredentialRefreshCompletesOnSameConnection(CancellationToken cancellationToken)
    {
        int calls = 0;
        var refreshing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var credentials = new TaskCompletionSource<SaslCredentials>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using KafkaConnection connection = CreateConnection(token =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return ValueTask.FromResult(ValidCredentials());
            }

            refreshing.TrySetResult();
            return new ValueTask<SaslCredentials>(credentials.Task.WaitAsync(token));
        });
        await connection.ConnectAsync(cancellationToken);
        Task renewal = connection.PerformReauthenticationAsync();
        try
        {
            await refreshing.Task.WaitAsync(cancellationToken);
            Task[] requests = Enumerable.Range(0, 16).Select(_ => ReadMetadataAsync(connection, cancellationToken)).ToArray();
            await Task.WhenAll(requests).WaitAsync(cancellationToken);
        }
        finally
        {
            credentials.TrySetResult(ValidCredentials());
            await renewal.WaitAsync(cancellationToken);
        }

        await ReadMetadataAsync(connection, cancellationToken);
        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(connection.IsConnected).IsTrue();
    }

    [Test]
    public async Task RejectedRenewal_ClosesAuthenticatedConnection(CancellationToken cancellationToken)
    {
        int calls = 0;
        using var logs = new CapturingLoggerProvider();
        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        await using KafkaConnection connection = CreateConnection(_ => ValueTask.FromResult(
            Interlocked.Increment(ref calls) == 1 ? ValidCredentials() : new SaslCredentials(SaslKafkaContainer.SaslUsername, "invalid")),
            logger: loggerFactory.CreateLogger<KafkaConnection>());
        await connection.ConnectAsync(cancellationToken);
        await ReadMetadataAsync(connection, cancellationToken);
        try
        {
            await connection.PerformReauthenticationAsync().WaitAsync(cancellationToken);
        }
        catch (AuthenticationException exception)
        {
            await Assert.That(exception.ErrorCode).IsEqualTo(Dekaf.Protocol.ErrorCode.SaslAuthenticationFailed);
        }

        await TestWait.WaitForConditionAsync(() => !connection.IsConnected, TimeSpan.FromSeconds(10),
            description: "broker disconnects rejected SASL session");
        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(logs.Entries.Count(entry => entry.LogLevel == LogLevel.Error &&
            entry.Message.Contains("SASL re-authentication failed", StringComparison.Ordinal))).IsEqualTo(1);
    }

    [Test]
    public async Task Dispose_DuringCredentialRefreshSettlesRenewal(CancellationToken cancellationToken)
    {
        int calls = 0;
        var refreshing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SaslCredentials>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using KafkaConnection connection = CreateConnection(token =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return ValueTask.FromResult(ValidCredentials());
            }

            refreshing.TrySetResult();
            return new ValueTask<SaslCredentials>(release.Task.WaitAsync(token));
        });
        await connection.ConnectAsync(cancellationToken);
        Task renewal = connection.PerformReauthenticationAsync();
        try
        {
            await refreshing.Task.WaitAsync(cancellationToken);
            await connection.DisposeAsync();
        }
        finally
        {
            release.TrySetResult(ValidCredentials());
            // Once disposal wins, the in-flight exchange may report its closed transport.
            try
            {
                await renewal.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) when (!connection.IsConnected) { }
        }

        await Assert.That(connection.IsConnected).IsFalse();
        await connection.PerformReauthenticationAsync();
        await Assert.That(calls).IsEqualTo(2);
    }

    private KafkaConnection CreateConnection(Func<CancellationToken, ValueTask<SaslCredentials>> credentials,
        bool automatic = false, ILogger<KafkaConnection>? logger = null, TimeSpan? requestTimeout = null)
    {
        BootstrapServerList.Endpoint endpoint = BootstrapServerList.Parse(kafka.BootstrapServers);
        return new KafkaConnection(endpoint.Host, endpoint.Port, $"reauth-{Guid.NewGuid():N}", new ConnectionOptions
        {
            SaslMechanism = SaslMechanism.Plain,
            SaslCredentialProvider = credentials,
            RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(10),
            SaslReauthenticationConfig = new SaslReauthenticationConfig
            {
                Enabled = automatic,
                MinSessionLifetimeMs = 0,
                ReauthenticationThreshold = 0.5
            }
        }, logger);
    }

    private static SaslCredentials ValidCredentials()
    {
        return new(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword);
    }

    private static async Task ReadMetadataAsync(KafkaConnection connection, CancellationToken cancellationToken)
    {
        MetadataResponse metadata = await connection.SendAsync<MetadataRequest, MetadataResponse>(new MetadataRequest { Topics = [] }, 9, cancellationToken);
        await Assert.That(metadata.Brokers.Count).IsGreaterThan(0);
    }
}
