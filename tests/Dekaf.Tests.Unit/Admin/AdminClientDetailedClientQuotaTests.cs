using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Admin;

public sealed class AdminClientDetailedClientQuotaTests
{
    private static readonly ClientQuotaEntity s_default = ClientQuotaEntity.For(
        ClientQuotaEntityComponent.User("alice"), ClientQuotaEntityComponent.ClientId(null));
    private static readonly ClientQuotaEntity s_named = ClientQuotaEntity.For(
        ClientQuotaEntityComponent.User("alice"), ClientQuotaEntityComponent.ClientId(""));

    [Test]
    public async Task MixedOutcomes_MatchCompleteIdentityRegardlessOfComponentOrder()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient client = admin;
        Setup(connection, request => new()
        {
            Entries = [Entry(request.Entries[1], ErrorCode.ClusterAuthorizationFailed, "original denial"),
                new() { Entity = request.Entries[0].Entity.Reverse().ToArray(), ErrorCode = ErrorCode.None }]
        });
        IReadOnlyDictionary<ClientQuotaEntity, AdminMutationResult> results = await admin.AlterClientQuotasDetailedAsync(Alterations());
        await Assert.That(results.Count).IsEqualTo(2);
        await Assert.That(results[s_default].IsSuccess).IsTrue();
        await Assert.That(results[s_named].Outcome).IsEqualTo(AdminMutationOutcome.Failed);
        await Assert.That(results[s_named].ErrorCode).IsEqualTo(ErrorCode.ClusterAuthorizationFailed);
        await Assert.That(results[s_named].ErrorMessage).IsEqualTo("original denial");
    }

    [Test]
    [Arguments(ErrorCode.NotController)]
    [Arguments(ErrorCode.ThrottlingQuotaExceeded)]
    public async Task ExplicitRejection_RetriesOnlyRejectedEntity(ErrorCode rejection)
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient client = admin;
        int calls = 0;
        Setup(connection, request =>
        {
            if (++calls == 1)
            {
                return new()
                {
                    Entries = [Entry(request.Entries[0]), Entry(request.Entries[1], rejection)]
                };
            }

            if (request.Entries.Count != 1 || request.Entries[0].Entity[1].EntityName != "")
            {
                throw new InvalidOperationException("Confirmed success was replayed.");
            }

            return new()
            {
                Entries = [Entry(request.Entries[0])]
            };
        });
        IReadOnlyDictionary<ClientQuotaEntity, AdminMutationResult> results = await admin.AlterClientQuotasDetailedAsync(Alterations());
        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(results.Values.All(static result => result.IsSuccess)).IsTrue();
    }

    [Test]
    [Arguments("io")]
    [Arguments("malformed")]
    [Arguments("timeout")]
    [Arguments("cancel")]
    public async Task FailureAfterDispatch_PreservesSuccessAndDoesNotReplay(string failure)
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient client = admin;
        using var cancellation = new CancellationTokenSource();
        int calls = 0;
        Setup(connection, request =>
        {
            if (++calls == 1)
            {
                return new()
                {
                    Entries = [Entry(request.Entries[0]), Entry(request.Entries[1], ErrorCode.NotController)]
                };
            }

            if (failure == "timeout")
            {
                return new()
                {
                    Entries = [Entry(request.Entries[0], ErrorCode.RequestTimedOut, "uncertain")]
                };
            }

            if (failure == "malformed")
            {
                throw new MalformedProtocolDataException("malformed frame");
            }

            if (failure == "cancel")
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }

            throw new IOException("lost response");
        });
        IReadOnlyDictionary<ClientQuotaEntity, AdminMutationResult> results = await admin.AlterClientQuotasDetailedAsync(Alterations(), cancellationToken: cancellation.Token);
        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(results[s_default].IsSuccess).IsTrue();
        await Assert.That(results[s_named].Outcome).IsEqualTo(AdminMutationOutcome.Unknown);
        await Assert.That(results[s_named].ErrorCode).IsEqualTo(failure == "timeout" ? ErrorCode.RequestTimedOut : (ErrorCode?)null);
    }

    [Test]
    public async Task MissingDuplicateAndUnrequestedResponses_DoNotInferSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient client = admin;
        Setup(connection, request => new()
        {
            Entries = [Entry(request.Entries[0]), Entry(request.Entries[0]),
            new() { Entity = [new() { EntityType = "user", EntityName = "unrequested" }] }]
        });
        IReadOnlyDictionary<ClientQuotaEntity, AdminMutationResult> results = await admin.AlterClientQuotasDetailedAsync(Alterations());
        await Assert.That(results.Count).IsEqualTo(2);
        await Assert.That(results.Values.All(static result => result.Outcome == AdminMutationOutcome.Unknown)).IsTrue();
    }

    [Test]
    public async Task ValidateOnlyAndInputSnapshot_SurviveCallerMutationAndRetries()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient client = admin;
        ClientQuotaEntityComponent[] components = [ClientQuotaEntityComponent.User(null)];
        ClientQuotaOperation[] operations = [ClientQuotaOperation.Set("consumer_byte_rate", 2048)];
        int calls = 0;
        Setup(connection, request =>
        {
            if (!request.ValidateOnly || request.Entries[0].Entity[0].EntityName is not null || request.Entries[0].Ops[0].Value != 2048)
            {
                throw new InvalidOperationException("Snapshot or validate-only flag changed.");
            }

            components[0] = ClientQuotaEntityComponent.User("changed");
            operations[0] = ClientQuotaOperation.RemoveValue("consumer_byte_rate");
            return new()
            {
                Entries = [Entry(request.Entries[0], ++calls == 1 ? ErrorCode.NotController : ErrorCode.None)]
            };
        });
        IReadOnlyDictionary<ClientQuotaEntity, AdminMutationResult> result = await admin.AlterClientQuotasDetailedAsync(
            [new() { Entity = new() { Components = components }, Operations = operations }], new()
            {
                ValidateOnly = true
            });
        await Assert.That(result[ClientQuotaEntity.ForUser(null)].IsSuccess).IsTrue();
        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(result.Keys.Single().Components is IList<ClientQuotaEntityComponent> { IsReadOnly: true }).IsTrue();
    }

    [Test]
    public async Task ZeroDeadline_IsNotAttemptedWithoutNetworkActivity()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient client = admin;
        IReadOnlyDictionary<ClientQuotaEntity, AdminMutationResult> results = await admin.AlterClientQuotasDetailedAsync(Alterations(), new()
        {
            TimeoutMs = 0
        });
        await Assert.That(results.Values.All(static result => result.Outcome == AdminMutationOutcome.NotAttempted
            && result.Exception is KafkaTimeoutException)).IsTrue();
        await Assert.That(connection.ReceivedCalls()).IsEmpty();
    }

    [Test]
    public async Task CancellationAfterResponse_PreservesConfirmedErrors()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient client = admin;
        using var cancellation = new CancellationTokenSource();
        Setup(connection, request =>
        {
            cancellation.Cancel();
            return new()
            {
                Entries = [Entry(request.Entries[0]), Entry(request.Entries[1], ErrorCode.NotController, "moved")]
            };
        });
        IReadOnlyDictionary<ClientQuotaEntity, AdminMutationResult> results = await admin.AlterClientQuotasDetailedAsync(Alterations(), cancellationToken: cancellation.Token);
        await Assert.That(results[s_default].IsSuccess).IsTrue();
        await Assert.That(results[s_named].ErrorCode).IsEqualTo(ErrorCode.NotController);
        await Assert.That(results[s_named].ErrorMessage).IsEqualTo("moved");
    }

    [Test]
    public async Task BrokerBootstrap_DoesNotRequireKnownController()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin(knownController: false);
        await using AdminClient client = admin;
        Setup(connection, request => new() { Entries = request.Entries.Select(entry => Entry(entry)).ToArray() });
        IReadOnlyDictionary<ClientQuotaEntity, AdminMutationResult> results = await admin.AlterClientQuotasDetailedAsync(Alterations());
        await Assert.That(results.Values.All(static result => result.IsSuccess)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Deadline_CancelsBlockedDiscoveryOrSend(bool dispatched)
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin(initializeMetadata: dispatched);
        await using AdminClient client = admin;
        int sends = 0;
        if (dispatched)
        {
            connection.SendAsync<AlterClientQuotasRequest, AlterClientQuotasResponse>(Arg.Any<AlterClientQuotasRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    Interlocked.Increment(ref sends);
                    return new ValueTask<AlterClientQuotasResponse>(WaitForCancellation<AlterClientQuotasResponse>(call.Arg<CancellationToken>()));
                });
        }
        else
        {
            connection.SendAsync<MetadataRequest, MetadataResponse>(Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
                .Returns(call => new ValueTask<MetadataResponse>(WaitForCancellation<MetadataResponse>(call.Arg<CancellationToken>())));
        }

        // A starved thread pool can let the deadline fire before the send is dispatched. That
        // run must still report NotAttempted, so check it, then lengthen the deadline until the
        // send is reached, instead of racing one fixed deadline against the scheduler.
        for (int timeoutMs = 1000; ; timeoutMs *= 2)
        {
            int sendsBefore = Volatile.Read(ref sends);
            IReadOnlyDictionary<ClientQuotaEntity, AdminMutationResult> results = await admin.AlterClientQuotasDetailedAsync(Alterations(), new()
            {
                TimeoutMs = timeoutMs
            });
            bool sent = Volatile.Read(ref sends) != sendsBefore;
            foreach (AdminMutationResult result in results.Values)
            {
                await Assert.That(result.Outcome).IsEqualTo(sent ? AdminMutationOutcome.Unknown : AdminMutationOutcome.NotAttempted);
                await Assert.That(result.Exception).IsTypeOf<KafkaTimeoutException>();
            }

            if (sent == dispatched)
            {
                break;
            }
        }
    }

    [Test]
    public async Task Deadline_AfterTransportRetries_TimeoutCarriesTheTransportFailure()
    {
        // Connecting to the controller keeps failing at the transport until the mutation's
        // deadline. The timeout must carry that failure itself, not the retry loop's
        // cancellation around it.
        (AdminClient admin, IKafkaConnection _) = CreateAdmin();
        await using AdminClient client = admin;
        var pool = (IConnectionPool)typeof(AdminClient)
            .GetField("_connectionPool", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(admin)!;
        int connectionAttempts = 0;
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<IKafkaConnection>>(_ =>
            {
                Interlocked.Increment(ref connectionAttempts);
                throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused);
            });

        // A deadline that fires before the first connection attempt has no transport failure to
        // carry. Lengthen it until an attempt runs, instead of racing a starved scheduler.
        for (int timeoutMs = 300; ; timeoutMs *= 2)
        {
            int attemptsBefore = Volatile.Read(ref connectionAttempts);
            IReadOnlyDictionary<ClientQuotaEntity, AdminMutationResult> results = await admin.AlterClientQuotasDetailedAsync(Alterations(), new()
            {
                TimeoutMs = timeoutMs
            });
            bool attempted = Volatile.Read(ref connectionAttempts) != attemptsBefore;
            foreach (AdminMutationResult result in results.Values)
            {
                await Assert.That(result.Outcome).IsEqualTo(AdminMutationOutcome.NotAttempted);
                await Assert.That(result.Exception).IsTypeOf<KafkaTimeoutException>();
                if (attempted)
                {
                    await Assert.That(result.Exception!.InnerException).IsTypeOf<System.Net.Sockets.SocketException>();
                }
            }

            if (attempted)
            {
                break;
            }
        }
    }

    private static async Task<T> WaitForCancellation<T>(CancellationToken token)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        throw new InvalidOperationException("Cancellation did not stop the blocked request.");
    }

    [Test]
    public async Task EmptyInvalidAndCancelledInput_DoNotInitialize()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient client = admin;
        await Assert.That((await admin.AlterClientQuotasDetailedAsync([])).Count).IsEqualTo(0);
        await Assert.ThrowsAsync<ArgumentNullException>(() => admin.AlterClientQuotasDetailedAsync(null!).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => admin.AlterClientQuotasDetailedAsync([], new() { TimeoutMs = -1 }).AsTask());
        await Assert.ThrowsAsync<OperationCanceledException>(() => admin.AlterClientQuotasDetailedAsync(Alterations(), cancellationToken: new(true)).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => admin.AlterClientQuotasDetailedAsync(
            [ClientQuotaAlteration.Set(s_default, "a", 1), ClientQuotaAlteration.Set(ClientQuotaEntity.For(s_default.Components.Reverse().ToArray()), "b", 2)]).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => admin.AlterClientQuotasDetailedAsync(
            [ClientQuotaAlteration.Set(ClientQuotaEntity.For(ClientQuotaEntityComponent.User(null), ClientQuotaEntityComponent.User("a")), "a", 1)]).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => admin.AlterClientQuotasDetailedAsync(
            [new() { Entity = s_default, Operations = [ClientQuotaOperation.Set("same", 1), ClientQuotaOperation.RemoveValue("same")] }]).AsTask());
        await Assert.That(connection.ReceivedCalls()).IsEmpty();
        IAdminClient unsupported = Substitute.For<IAdminClient>();
        await Assert.ThrowsAsync<NotSupportedException>(() => unsupported.AlterClientQuotasDetailedAsync([]).AsTask());
    }

    private static ClientQuotaAlteration[] Alterations()
    {
        return [ClientQuotaAlteration.Set(s_default, "consumer_byte_rate", 1024), ClientQuotaAlteration.Remove(s_named, "producer_byte_rate")];
    }

    private static (AdminClient, IKafkaConnection) CreateAdmin(bool initializeMetadata = true, bool knownController = true)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.BrokerId.Returns(1);
        connection.Host.Returns("localhost");
        connection.Port.Returns(9092);
        connection.IsConnected.Returns(true);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(connection));
        pool.GetConnectionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(connection));
        var metadata = new MetadataResponse
        {
            Brokers = [new() { NodeId = 1, Host = "localhost", Port = 9092 }],
            ControllerId = knownController ? 1 : -1,
            Topics = []
        };
        var manager = new MetadataManager(pool, ["localhost:9092"]);
        if (initializeMetadata)
        {
            manager.Metadata.Update(metadata);
        }

        manager.SetApiVersion(ApiKey.Metadata, 9, 13);
        manager.SetApiVersion(ApiKey.AlterClientQuotas, 0, 1);
        connection.SendAsync<MetadataRequest, MetadataResponse>(Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(metadata));
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(Arg.Any<ApiVersionsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys = [new(ApiKey.Metadata, 9, 13), new(ApiKey.AlterClientQuotas, 0, 1)]
            }));
        return (new AdminClient(new AdminClientOptions
        {
            BootstrapServers = ["localhost:9092"],
            RetryBackoffMs = 1,
            RetryBackoffMaxMs = 1
        }, pool, manager), connection);
    }

    private static AlterClientQuotasResponseEntry Entry(AlterClientQuotasRequestEntry entry, ErrorCode code = ErrorCode.None, string? message = null)
    {
        return new()
        {
            Entity = entry.Entity,
            ErrorCode = code,
            ErrorMessage = message
        };
    }

    private static void Setup(IKafkaConnection connection, Func<AlterClientQuotasRequest, AlterClientQuotasResponse> response)
    {
        connection.SendAsync<AlterClientQuotasRequest, AlterClientQuotasResponse>(Arg.Any<AlterClientQuotasRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call => ValueTask.FromResult(response(call.Arg<AlterClientQuotasRequest>())));
    }
}
