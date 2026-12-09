using System.Net.Sockets;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Producer;

[Timeout(15_000)]
public sealed class IdempotentInitializationTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InitializeAsync_ConnectionFailure_TriesNextBroker(bool dnsFailure, CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness();
        Exception failure = dnsFailure
            ? new DnsResolutionException("offline-broker", 9092, new SocketException((int)SocketError.HostNotFound))
            : new SocketException((int)SocketError.ConnectionRefused);
        harness.Connect = (id, _) => id == harness.BrokerIds[0]
            ? ValueTask.FromException<IKafkaConnection>(failure)
            : ValueTask.FromResult(harness.Connections[id]);

        await harness.Producer.InitializeAsync(cancellationToken);

        await Assert.That(harness.ConnectionAttempts.Take(2).ToArray()).IsEquivalentTo(harness.BrokerIds);
        await Assert.That(harness.Requests.Single().BrokerId).IsEqualTo(harness.BrokerIds[1]);
        await AssertInitializedAsync(harness);
    }

    [Test]
    public async Task InitializeAsync_ConnectionDisposedDuringSetup_TriesNextBroker(CancellationToken cancellationToken)
    {
        // A connection retired by pool churn between lease and send is a transient failure
        // of that broker, not of the producer.
        await using var harness = new ProducerInitializationHarness();
        harness.Connect = (id, _) => id == harness.BrokerIds[0]
            ? ValueTask.FromException<IKafkaConnection>(new ObjectDisposedException("KafkaConnection"))
            : ValueTask.FromResult(harness.Connections[id]);

        await harness.Producer.InitializeAsync(cancellationToken);

        await Assert.That(harness.Requests.Single().BrokerId).IsEqualTo(harness.BrokerIds[1]);
        await AssertInitializedAsync(harness);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InitializeAsync_ClientRoutingFailure_TriesNextBroker(bool unknownBroker, CancellationToken cancellationToken)
    {
        // The pool reports these as InvalidOperationException subtypes: no endpoint for the
        // broker yet, or a restarting broker that drops every connection it accepts. Both are
        // failures of that one broker.
        await using var harness = new ProducerInitializationHarness();
        Exception failure = unknownBroker
            ? new UnknownBrokerException(harness.BrokerIds[0])
            : new ConnectionSetupExhaustedException(3);
        harness.Connect = (id, _) => id == harness.BrokerIds[0]
            ? ValueTask.FromException<IKafkaConnection>(failure)
            : ValueTask.FromResult(harness.Connections[id]);

        await harness.Producer.InitializeAsync(cancellationToken);

        await Assert.That(harness.Requests.Single().BrokerId).IsEqualTo(harness.BrokerIds[1]);
        await AssertInitializedAsync(harness);
    }

    [Test]
    public async Task InitializeAsync_EveryBrokerUnknownToThePool_RefreshesMetadataBeforeTheNextRound(
        CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness();
        bool refreshAttempted = false;
        foreach (IKafkaConnection connection in harness.Connections.Values)
        {
            // A refresh negotiates API versions on a test connection before it asks for metadata.
            connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    Arg.Any<ApiVersionsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    refreshAttempted = true;
                    return ValueTask.FromException<ApiVersionsResponse>(
                        new SocketException((int)SocketError.ConnectionReset));
                });
        }

        int firstRound = harness.BrokerIds.Length;
        harness.Connect = (id, _) =>
        {
            if (firstRound > 0)
            {
                firstRound--;
                return ValueTask.FromException<IKafkaConnection>(new UnknownBrokerException(id));
            }

            return harness.Connections.TryGetValue(id, out IKafkaConnection? connection)
                ? ValueTask.FromResult(connection)
                : ValueTask.FromException<IKafkaConnection>(new SocketException((int)SocketError.ConnectionRefused));
        };

        await harness.Producer.InitializeAsync(cancellationToken);

        // Only newer metadata gives the pool an endpoint, so the round is not simply repeated.
        await Assert.That(refreshAttempted).IsTrue();
        await AssertInitializedAsync(harness);
    }

    [Test]
    public async Task InitializeAsync_NoBrokersInMetadata_RefreshesAndRetries(CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness();
        BrokerMetadata[] brokers = harness.Metadata.Metadata.GetBrokers()
            .Select(broker => new BrokerMetadata { NodeId = broker.NodeId, Host = broker.Host, Port = broker.Port })
            .ToArray();
        harness.Metadata.Metadata.Update(new MetadataResponse { Brokers = [], Topics = [] });
        bool refreshAttempted = false;
        harness.Connect = (id, _) =>
        {
            if (!refreshAttempted)
            {
                // The empty broker list triggers a metadata refresh, which reaches the bootstrap
                // endpoint first. Restore the brokers as a successful refresh would have.
                refreshAttempted = true;
                harness.Metadata.Metadata.Update(new MetadataResponse { Brokers = brokers, Topics = [] });
                return ValueTask.FromException<IKafkaConnection>(
                    new SocketException((int)SocketError.ConnectionRefused));
            }

            return ValueTask.FromResult(harness.Connections[id]);
        };

        await harness.Producer.InitializeAsync(cancellationToken);

        await Assert.That(refreshAttempted).IsTrue();
        await Assert.That(harness.Requests.Count).IsEqualTo(1);
        await AssertInitializedAsync(harness);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    public async Task InitializeAsync_RetryableSendFailure_TriesNextBroker(int failureKind, CancellationToken cancellationToken)
    {
        Exception failure = failureKind switch
        {
            0 => new SocketException((int)SocketError.ConnectionReset),
            1 => new IOException("Connection closed unexpectedly"),
            2 => new KafkaException(ErrorCode.NetworkException, "Connection lost"),
            3 => new KafkaTimeoutException("Request timed out"),
            _ => new TimeoutException("Connection setup timed out")
        };
        await using var harness = new ProducerInitializationHarness();
        harness.Send = (id, _) => id == harness.BrokerIds[0]
            ? ValueTask.FromException<InitProducerIdResponse>(failure)
            : ValueTask.FromResult(Success());

        await harness.Producer.InitializeAsync(cancellationToken);

        await Assert.That(harness.Requests.Select(r => r.BrokerId).ToArray()).IsEquivalentTo(harness.BrokerIds);
        await AssertInitializedAsync(harness);
    }

    [Test]
    public async Task InitializeAsync_RetriableResponses_RotatesAndRetriesWholeRound(CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness();
        harness.Send = (_, _) => ValueTask.FromResult(harness.Requests.Count <= 4
            ? new InitProducerIdResponse { ErrorCode = ErrorCode.CoordinatorLoadInProgress }
            : Success());

        await harness.Producer.InitializeAsync(cancellationToken);

        int[] expectedOrder = new[]
        {
            harness.BrokerIds[0], harness.BrokerIds[1],
            harness.BrokerIds[0], harness.BrokerIds[1], harness.BrokerIds[0]
        };
        await Assert.That(harness.Requests.Select(r => r.BrokerId).SequenceEqual(expectedOrder)).IsTrue();
        await AssertInitializedAsync(harness);
    }

    [Test]
    public async Task InitializeAsync_MetadataChangesBetweenRounds_UsesCurrentBrokers(CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness();
        Dekaf.Metadata.BrokerNode remainingBroker = harness.Metadata.Metadata.GetBrokers()[1];
        harness.Send = (_, _) =>
        {
            if (harness.Requests.Count == 2)
            {
                harness.Metadata.Metadata.Update(new MetadataResponse
                {
                    Brokers = [new BrokerMetadata
                    {
                        NodeId = remainingBroker.NodeId,
                        Host = remainingBroker.Host,
                        Port = remainingBroker.Port
                    }],
                    Topics = []
                });
            }

            return ValueTask.FromResult(harness.Requests.Count <= 2
                ? new InitProducerIdResponse { ErrorCode = ErrorCode.CoordinatorLoadInProgress }
                : Success());
        };

        await harness.Producer.InitializeAsync(cancellationToken);

        int[] expectedOrder = new[] { harness.BrokerIds[0], remainingBroker.NodeId, remainingBroker.NodeId };
        await Assert.That(harness.Requests.Select(r => r.BrokerId).SequenceEqual(expectedOrder)).IsTrue();
        await AssertInitializedAsync(harness);
    }

    [Test]
    [Arguments(ErrorCode.ClusterAuthorizationFailed)]
    [Arguments(ErrorCode.TransactionalIdAuthorizationFailed)]
    [Arguments(ErrorCode.UnsupportedVersion)]
    public async Task InitializeAsync_FatalResponse_DoesNotRetry(ErrorCode errorCode, CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness();
        harness.Send = (_, _) => ValueTask.FromResult(new InitProducerIdResponse { ErrorCode = errorCode });

        KafkaException? exception = await Assert.That(async () => await harness.Producer.InitializeAsync(cancellationToken))
            .Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(errorCode);
        await Assert.That(harness.Requests.Count).IsEqualTo(1);
        await Assert.That(harness.Producer.RecordAccumulator.ProducerId).IsEqualTo(-1L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InitializeAsync_FatalException_PreservesExceptionWithoutRetry(bool authenticationFailure, CancellationToken cancellationToken)
    {
        Exception failure = authenticationFailure
            ? new AuthenticationException("Invalid credentials")
            : new InvalidOperationException("Invalid client state");
        await using var harness = new ProducerInitializationHarness();
        harness.Connect = (_, _) => ValueTask.FromException<IKafkaConnection>(failure);

        Exception? exception = await Assert.That(async () => await harness.Producer.InitializeAsync(cancellationToken))
            .Throws<Exception>();

        await Assert.That(ReferenceEquals(exception, failure)).IsTrue();
        await Assert.That(harness.ConnectionAttempts.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InitializeAsync_AllBrokersUnavailable_TimeoutPreservesLastTransportFailure(
        bool dnsFailure, CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness(maxBlockMs: 1000, retryBackoffMs: 10_000, manualMaxBlock: true);
        var firstFailure = new SocketException((int)SocketError.ConnectionRefused);
        Exception lastFailure = dnsFailure
            ? new DnsResolutionException("last-broker", 9093, firstFailure)
            : new IOException("Last broker disconnected", firstFailure);
        var roundTried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Connect = (id, _) =>
        {
            if (id == harness.BrokerIds[1])
            {
                roundTried.TrySetResult();
            }

            return ValueTask.FromException<IKafkaConnection>(id == harness.BrokerIds[0] ? firstFailure : lastFailure);
        };

        KafkaTimeoutException exception = await TimeOutAfterAsync(harness, roundTried.Task, cancellationToken);

        await Assert.That(exception.Configured).IsEqualTo(TimeSpan.FromMilliseconds(1000));
        await Assert.That(exception.TimeoutKind).IsEqualTo(TimeoutKind.Api);
        await Assert.That(exception.Elapsed).IsLessThan(TimeSpan.FromSeconds(5));
        await Assert.That(exception.Message).Contains("InitProducerId");
        await Assert.That(ReferenceEquals(exception.InnerException, lastFailure)).IsTrue();
        await Assert.That(ReferenceEquals(exception.InnerException!.InnerException, firstFailure)).IsTrue();
        await Assert.That(harness.ConnectionAttempts.ToArray()).IsEquivalentTo(harness.BrokerIds);
    }

    [Test]
    public async Task InitializeAsync_RetriableResponsesUntilDeadline_PreservesErrorCode(CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness(maxBlockMs: 1000, retryBackoffMs: 10_000, manualMaxBlock: true);
        Task roundAnswered = AnswerLoadInProgressUntilRoundEnds(harness);

        KafkaTimeoutException exception = await TimeOutAfterAsync(harness, roundAnswered, cancellationToken);

        await Assert.That(((KafkaException)exception.InnerException!).ErrorCode).IsEqualTo(ErrorCode.CoordinatorLoadInProgress);
        await Assert.That(exception.Elapsed).IsLessThan(TimeSpan.FromSeconds(5));
        await Assert.That(harness.Requests.Count).IsEqualTo(2);
    }

    [Test]
    public async Task InitializeAsync_TransportFailuresRecoverOnNextRound_Succeeds(CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness();
        harness.Connect = (id, _) => harness.ConnectionAttempts.Count <= 2
            ? ValueTask.FromException<IKafkaConnection>(new SocketException((int)SocketError.ConnectionRefused))
            : ValueTask.FromResult(harness.Connections[id]);

        await harness.Producer.InitializeAsync(cancellationToken);

        int[] expectedOrder = new[] { harness.BrokerIds[0], harness.BrokerIds[1], harness.BrokerIds[0] };
        await Assert.That(harness.ConnectionAttempts.Take(3).SequenceEqual(expectedOrder)).IsTrue();
        await AssertInitializedAsync(harness);
    }

    [Test]
    public async Task InitializeAsync_CancelDuringBackoff_DoesNotAttemptAnotherRound(CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness(retryBackoffMs: 10_000);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var requestsObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Send = (_, _) =>
        {
            if (harness.Requests.Count == 2)
            {
                requestsObserved.TrySetResult();
            }

            return ValueTask.FromResult(new InitProducerIdResponse { ErrorCode = ErrorCode.CoordinatorLoadInProgress });
        };

        Task initialization = harness.Producer.InitializeAsync(caller.Token).AsTask();
        await requestsObserved.Task.WaitAsync(cancellationToken);
        await Assert.That(harness.Requests.Count).IsEqualTo(2);
        await Assert.That(initialization.IsCompleted).IsFalse();
        caller.Cancel();

        await Assert.That(() => initialization).Throws<OperationCanceledException>();
        await Assert.That(harness.Requests.Count).IsEqualTo(2);
    }

    [Test]
    public async Task InitializeAsync_TimeoutThenRecovery_CanInitializeAgain(CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness(maxBlockMs: 1000, retryBackoffMs: 10_000, manualMaxBlock: true);
        Task roundAnswered = AnswerLoadInProgressUntilRoundEnds(harness);
        await TimeOutAfterAsync(harness, roundAnswered, cancellationToken);

        harness.Send = (_, _) => ValueTask.FromResult(Success());
        await harness.Producer.InitializeAsync(cancellationToken);

        await AssertInitializedAsync(harness);
    }

    [Test]
    public async Task InitializeAsync_NoKnownBrokers_RefreshesMetadataUntilMaxBlock(CancellationToken cancellationToken)
    {
        // An empty broker list is a transient metadata state (every broker restarting), not a
        // configuration error: refresh and retry until MaxBlockMs, then report the timeout.
        // max.block.ms expires while the first refresh is still trying to connect: the timeout
        // must name the missing brokers, not the cancellation that ended the refresh.
        await using var harness = new ProducerInitializationHarness(maxBlockMs: 200, manualMaxBlock: true);
        harness.Metadata.Metadata.Update(new MetadataResponse { Brokers = [], Topics = [] });
        var refreshConnecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Connect = async (_, token) =>
        {
            refreshConnecting.TrySetResult();
            await WaitForCancellationAsync(token);
            throw new SocketException((int)SocketError.ConnectionRefused);
        };

        KafkaTimeoutException exception = await TimeOutAfterAsync(harness, refreshConnecting.Task, cancellationToken);

        await Assert.That(exception.TimeoutKind).IsEqualTo(TimeoutKind.Api);
        await Assert.That(exception.InnerException).IsTypeOf<KafkaException>();
        await Assert.That(((KafkaException)exception.InnerException!).ErrorCode).IsEqualTo(ErrorCode.BrokerNotAvailable);
        await Assert.That(harness.ConnectionAttempts.Count).IsGreaterThan(0);
        await Assert.That(harness.Requests.Count).IsEqualTo(0);
    }

    [Test]
    public async Task InitializeAsync_NoKnownBrokersThenRefreshFindsThem_StallDoesNotBlameMissingBrokers(
        CancellationToken cancellationToken)
    {
        // The refresh finds brokers, then the InitProducerId send to them stalls until
        // max.block.ms. Brokers existed, so the timeout must not name BrokerNotAvailable.
        await using var harness = new ProducerInitializationHarness(maxBlockMs: 1000, manualMaxBlock: true);
        BrokerMetadata[] brokers = harness.Metadata.Metadata.GetBrokers()
            .Select(broker => new BrokerMetadata { NodeId = broker.NodeId, Host = broker.Host, Port = broker.Port })
            .ToArray();
        harness.Metadata.Metadata.Update(new MetadataResponse { Brokers = [], Topics = [] });
        bool refreshAttempted = false;
        harness.Connect = (id, _) =>
        {
            if (!refreshAttempted)
            {
                // The refresh reaches the bootstrap endpoint first; restore the brokers as a
                // successful refresh would have.
                refreshAttempted = true;
                harness.Metadata.Metadata.Update(new MetadataResponse { Brokers = brokers, Topics = [] });
                return ValueTask.FromException<IKafkaConnection>(
                    new SocketException((int)SocketError.ConnectionRefused));
            }

            return ValueTask.FromResult(harness.Connections[id]);
        };
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Send = async (_, token) =>
        {
            stalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Success();
        };

        KafkaTimeoutException exception = await TimeOutAfterAsync(harness, stalled.Task, cancellationToken);

        await Assert.That(refreshAttempted).IsTrue();
        await Assert.That(harness.Requests.Count).IsEqualTo(1);
        await Assert.That(exception.InnerException is KafkaException { ErrorCode: ErrorCode.BrokerNotAvailable })
            .IsFalse();
        await Assert.That(exception.InnerException).IsAssignableTo<OperationCanceledException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InitializeAsync_StalledOperation_RespectsMaxBlock(bool duringConnect, CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness(maxBlockMs: 1000, manualMaxBlock: true);
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (duringConnect)
        {
            harness.Connect = async (_, token) =>
            {
                stalled.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return harness.Connections[1];
            };
        }
        else
        {
            harness.Send = async (_, token) =>
            {
                stalled.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return Success();
            };
        }

        KafkaTimeoutException exception = await TimeOutAfterAsync(harness, stalled.Task, cancellationToken);

        await Assert.That(exception.Elapsed).IsLessThan(TimeSpan.FromSeconds(5));
        await Assert.That(harness.ConnectionAttempts.Count).IsEqualTo(1);
    }

    [Test]
    public async Task InitializeAsync_TransportFailureAfterMaxBlockTokenFired_TimesOutWithTransportCause(
        CancellationToken cancellationToken)
    {
        // The socket reports its failure only once the max.block.ms token has fired. The caller
        // must see the timeout carrying that failure, not the raw transport exception. (Only a
        // send can surface this: the pool maps a cancelled connection setup itself.)
        await using var harness = new ProducerInitializationHarness(maxBlockMs: 300, manualMaxBlock: true);
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Send = async (_, token) =>
        {
            sending.TrySetResult();
            await WaitForCancellationAsync(token);
            throw new SocketException((int)SocketError.ConnectionReset);
        };

        KafkaTimeoutException exception = await TimeOutAfterAsync(harness, sending.Task, cancellationToken);

        await Assert.That(exception.InnerException).IsTypeOf<SocketException>();
    }

    [Test]
    public async Task InitializeAsync_TransportFailureAfterCallerCancellation_ThrowsOperationCanceled(
        CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Send = async (_, token) =>
        {
            started.SetResult();
            await WaitForCancellationAsync(token);
            throw new SocketException((int)SocketError.ConnectionReset);
        };

        Task initialization = harness.Producer.InitializeAsync(caller.Token).AsTask();
        await started.Task.WaitAsync(cancellationToken);
        caller.Cancel();

        await Assert.That(() => initialization).Throws<OperationCanceledException>();
    }

    /// <summary>
    /// Starts initialization, expires its max.block.ms budget once <paramref name="reached"/>
    /// completes, and returns the timeout. Expiring at an observed step, instead of on a wall-clock
    /// timer, keeps a loaded machine (GC pauses, a busy thread pool) from expiring the budget
    /// before the step the test is about.
    /// </summary>
    private static async Task<KafkaTimeoutException> TimeOutAfterAsync(
        ProducerInitializationHarness harness, Task reached, CancellationToken cancellationToken)
    {
        Task initialization = harness.Producer.InitializeAsync(cancellationToken).AsTask();
        await reached.WaitAsync(cancellationToken);
        harness.ExpireMaxBlock();

        KafkaTimeoutException? exception = await Assert.That(() => initialization).Throws<KafkaTimeoutException>();
        return exception!;
    }

    /// <summary>
    /// Answers every InitProducerId with CoordinatorLoadInProgress; the returned task completes
    /// once every broker of the first round has been asked.
    /// </summary>
    private static Task AnswerLoadInProgressUntilRoundEnds(ProducerInitializationHarness harness)
    {
        var roundAnswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Send = (_, _) =>
        {
            if (harness.Requests.Count == harness.BrokerIds.Length)
            {
                roundAnswered.TrySetResult();
            }

            return ValueTask.FromResult(new InitProducerIdResponse { ErrorCode = ErrorCode.CoordinatorLoadInProgress });
        };
        return roundAnswered.Task;
    }

    private static async Task WaitForCancellationAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InitializeAsync_CallerCancellation_StopsInFlightOperation(bool duringConnect, CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (duringConnect)
        {
            harness.Connect = async (_, token) =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return harness.Connections[1];
            };
        }
        else
        {
            harness.Send = async (_, token) =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return Success();
            };
        }

        Task initialization = harness.Producer.InitializeAsync(caller.Token).AsTask();
        await started.Task.WaitAsync(cancellationToken);
        caller.Cancel();

        await Assert.That(() => initialization).Throws<OperationCanceledException>();
        await Assert.That(harness.ConnectionAttempts.Count).IsEqualTo(1);
        // Cancellation must release both initialization locks and leave initialization retryable.
        harness.Connect = (id, _) => ValueTask.FromResult(harness.Connections[id]);
        harness.Send = (_, _) => ValueTask.FromResult(Success());
        await harness.Producer.InitializeAsync(cancellationToken);
        await AssertInitializedAsync(harness);
    }

    [Test]
    public async Task InitializeAsync_PreCancelled_DoesNotConnect(CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness();
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        await Assert.That(async () => await harness.Producer.InitializeAsync(caller.Token)).Throws<OperationCanceledException>();
        await Assert.That(harness.ConnectionAttempts.Count).IsEqualTo(0);
    }

    [Test]
    public async Task InitializeAsync_ConcurrentCalls_ObtainOnlyOneProducerId(CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Send = async (_, token) =>
        {
            started.SetResult();
            await release.Task.WaitAsync(token);
            return Success();
        };

        Task first = harness.Producer.InitializeAsync(cancellationToken).AsTask();
        await started.Task.WaitAsync(cancellationToken);
        Task second = harness.Producer.InitializeAsync(cancellationToken).AsTask();
        release.SetResult();
        await Task.WhenAll(first, second);
        await harness.Producer.InitializeAsync(cancellationToken);

        await Assert.That(harness.Requests.Count).IsEqualTo(1);
        await AssertInitializedAsync(harness);
    }

    [Test]
    [Arguments(false, null)]
    [Arguments(true, "transactional-producer")]
    public async Task InitializeAsync_NonIdempotentOrTransactional_DoesNotRequestProducerId(bool idempotent, string? transactionalId, CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness(idempotent: idempotent, transactionalId: transactionalId);
        await harness.Producer.InitializeAsync(cancellationToken);
        await Assert.That(harness.Requests.Count).IsEqualTo(0);
    }

    [Test]
    public async Task BumpEpochForRecovery_BelowMaxValue_BumpsLocallyWithoutRequest(CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness();
        await harness.Producer.InitializeAsync(cancellationToken);
        RecordAccumulator accumulator = harness.Producer.RecordAccumulator;
        accumulator.GetAndIncrementSequence(s_tp0, 10);
        accumulator.GetAndIncrementSequence(s_tp1, 20);

        ValueTask<ProducerIdAndEpoch> bump = harness.Producer.BumpEpochForRecoveryAsync(7, ErrorCode.OutOfOrderSequenceNumber, cancellationToken);

        await Assert.That(bump.IsCompletedSuccessfully).IsTrue();
        ProducerIdAndEpoch state = await bump;
        await Assert.That(state.ProducerId).IsEqualTo(1234L);
        await Assert.That(state.Epoch).IsEqualTo((short)8);
        await Assert.That(accumulator.ProducerId).IsEqualTo(1234L);
        await Assert.That(accumulator.ProducerEpoch).IsEqualTo((short)8);
        // The bump touches no counter; each partition restarts at 0 on its next send under epoch 8.
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 1)).IsEqualTo(10);
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 1, state, out bool restarted)).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp1, 1, state, out restarted)).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();
        await Assert.That(harness.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task BumpEpochForRecovery_AlreadyBumped_ReturnsCurrentStateAndKeepsItsSequences(CancellationToken cancellationToken)
    {
        // Two send loops report epoch 7, or a successor of a rejected batch reports it after its
        // head already triggered the bump. The second call must not bump again, and must not
        // touch the sequences already assigned under epoch 8: the re-stamped head holds 0..2.
        await using var harness = new ProducerInitializationHarness();
        await harness.Producer.InitializeAsync(cancellationToken);
        RecordAccumulator accumulator = harness.Producer.RecordAccumulator;
        accumulator.GetAndIncrementSequence(s_tp0, 10);
        accumulator.GetAndIncrementSequence(s_tp1, 20);
        ProducerIdAndEpoch first = await harness.Producer.BumpEpochForRecoveryAsync(7, ErrorCode.OutOfOrderSequenceNumber, cancellationToken);
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 3, first, out _)).IsEqualTo(0);

        ValueTask<ProducerIdAndEpoch> second = harness.Producer.BumpEpochForRecoveryAsync(7, ErrorCode.OutOfOrderSequenceNumber, cancellationToken);

        await Assert.That(second.IsCompletedSuccessfully).IsTrue();
        ProducerIdAndEpoch state = await second;
        await Assert.That(state).IsSameReferenceAs(first);
        await Assert.That(state.Epoch).IsEqualTo((short)8);
        await Assert.That(accumulator.ProducerEpoch).IsEqualTo((short)8);
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 1, state, out bool restarted)).IsEqualTo(3);
        await Assert.That(restarted).IsFalse();
        // A partition that has not sent under epoch 8 yet restarts on its next send.
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp1, 1, state, out restarted)).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();
        await Assert.That(harness.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task BumpEpochForRecovery_AtMaxValue_AfterReset_LateRequestKeepsNewProducerIdSequences(CancellationToken cancellationToken)
    {
        // The replacement ID restarted every partition; a late request for the exhausted epoch
        // must leave a partition that already produced under the new ID alone.
        await using var harness = new ProducerInitializationHarness();
        await harness.Producer.InitializeAsync(cancellationToken);
        RecordAccumulator accumulator = harness.Producer.RecordAccumulator;
        await ExhaustEpochSpaceAsync(harness, cancellationToken);
        accumulator.GetAndIncrementSequence(s_tp0, 10);
        accumulator.GetAndIncrementSequence(s_tp1, 20);
        harness.Send = (_, _) => ValueTask.FromResult(ReplacementProducerId());
        ProducerIdAndEpoch replaced = await harness.Producer.BumpEpochForRecoveryAsync(short.MaxValue, ErrorCode.OutOfOrderSequenceNumber, cancellationToken);
        // Partitions restart lazily under the replacement ID, on their first send under it.
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp1, 3, replaced, out bool restarted)).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();

        ProducerIdAndEpoch state = await harness.Producer.BumpEpochForRecoveryAsync(short.MaxValue, ErrorCode.OutOfOrderSequenceNumber, cancellationToken);

        await Assert.That(state).IsSameReferenceAs(replaced);
        await Assert.That(state.ProducerId).IsEqualTo(5678L);
        await Assert.That(state.Epoch).IsEqualTo((short)0);
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp1, 1, state, out restarted)).IsEqualTo(3);
        await Assert.That(restarted).IsFalse();
        await Assert.That(harness.Requests.Count).IsEqualTo(2);
    }

    [Test]
    public async Task BumpEpochForRecovery_AtMaxValue_RequestsNewProducerIdAndRestartsAllSequences(CancellationToken cancellationToken)
    {
        // Regression: the local bump used to throw "Producer epoch overflow — requires producer
        // restart" at short.MaxValue. Java replaces the producer ID instead (resetIdempotentProducerId).
        await using var harness = new ProducerInitializationHarness();
        await harness.Producer.InitializeAsync(cancellationToken);
        RecordAccumulator accumulator = harness.Producer.RecordAccumulator;
        await ExhaustEpochSpaceAsync(harness, cancellationToken);
        accumulator.GetAndIncrementSequence(s_tp0, 10);
        accumulator.GetAndIncrementSequence(s_tp1, 20);
        harness.Send = (_, _) => ValueTask.FromResult(ReplacementProducerId());

        ProducerIdAndEpoch state = await harness.Producer.BumpEpochForRecoveryAsync(short.MaxValue, ErrorCode.OutOfOrderSequenceNumber, cancellationToken);

        await Assert.That(state.ProducerId).IsEqualTo(5678L);
        await Assert.That(state.Epoch).IsEqualTo((short)0);
        await Assert.That(accumulator.ProducerId).IsEqualTo(5678L);
        await Assert.That(accumulator.ProducerEpoch).IsEqualTo((short)0);
        // The broker holds no state for the new ID, so every partition restarts at 0, not only
        // Tp0: lazily, on its first send under the new ID, like the restart after a bump.
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 1, state, out bool restarted)).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp1, 1, state, out restarted)).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();
        await Assert.That(harness.Requests.Count).IsEqualTo(2);
        (int _, InitProducerIdRequest resetRequest) = harness.Requests[1];
        await Assert.That(resetRequest.TransactionalId).IsNull();
        await Assert.That(resetRequest.ProducerId).IsEqualTo(-1L);
        await Assert.That(resetRequest.ProducerEpoch).IsEqualTo((short)-1);
    }

    [Test]
    public async Task BumpEpochForRecovery_AtMaxValue_ConcurrentSenders_RequestOneProducerId(CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness();
        await harness.Producer.InitializeAsync(cancellationToken);
        await ExhaustEpochSpaceAsync(harness, cancellationToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Send = async (_, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return ReplacementProducerId();
        };

        Task<ProducerIdAndEpoch> first = harness.Producer.BumpEpochForRecoveryAsync(short.MaxValue, ErrorCode.OutOfOrderSequenceNumber, cancellationToken).AsTask();
        await started.Task.WaitAsync(cancellationToken);
        Task<ProducerIdAndEpoch> second = harness.Producer.BumpEpochForRecoveryAsync(short.MaxValue, ErrorCode.OutOfOrderSequenceNumber, cancellationToken).AsTask();
        release.SetResult();
        ProducerIdAndEpoch[] states = await Task.WhenAll(first, second);

        await Assert.That(states[0].ProducerId).IsEqualTo(5678L);
        await Assert.That(states[1].ProducerId).IsEqualTo(5678L);
        await Assert.That(states[0].Epoch).IsEqualTo((short)0);
        await Assert.That(states[1].Epoch).IsEqualTo((short)0);
        await Assert.That(harness.Requests.Count).IsEqualTo(2);
    }

    [Test]
    public async Task BumpEpochForRecovery_AtMaxValue_AfterReset_StaleExpectedEpochDoesNotRequestAgain(CancellationToken cancellationToken)
    {
        // A response for a batch sent under the exhausted ID can still arrive after the reset and
        // signal a bump for short.MaxValue; it must not replace the producer ID a second time.
        await using var harness = new ProducerInitializationHarness();
        await harness.Producer.InitializeAsync(cancellationToken);
        await ExhaustEpochSpaceAsync(harness, cancellationToken);
        harness.Send = (_, _) => ValueTask.FromResult(ReplacementProducerId());
        await harness.Producer.BumpEpochForRecoveryAsync(short.MaxValue, ErrorCode.OutOfOrderSequenceNumber, cancellationToken);

        ProducerIdAndEpoch state = await harness.Producer.BumpEpochForRecoveryAsync(short.MaxValue, ErrorCode.OutOfOrderSequenceNumber, cancellationToken);

        await Assert.That(state.ProducerId).IsEqualTo(5678L);
        await Assert.That(state.Epoch).IsEqualTo((short)0);
        await Assert.That(harness.Requests.Count).IsEqualTo(2);
    }

    [Test]
    public async Task BumpEpochForRecovery_AtMaxValue_RequestFailure_KeepsStateAndRetriesLater(CancellationToken cancellationToken)
    {
        await using var harness = new ProducerInitializationHarness();
        await harness.Producer.InitializeAsync(cancellationToken);
        RecordAccumulator accumulator = harness.Producer.RecordAccumulator;
        await ExhaustEpochSpaceAsync(harness, cancellationToken);
        accumulator.GetAndIncrementSequence(s_tp0, 10);
        harness.Send = (_, _) => ValueTask.FromResult(new InitProducerIdResponse { ErrorCode = ErrorCode.ClusterAuthorizationFailed });

        KafkaException? exception = await Assert.That(async () =>
                await harness.Producer.BumpEpochForRecoveryAsync(short.MaxValue, ErrorCode.OutOfOrderSequenceNumber, cancellationToken))
            .Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.ClusterAuthorizationFailed);
        await Assert.That(accumulator.ProducerId).IsEqualTo(1234L);
        await Assert.That(accumulator.ProducerEpoch).IsEqualTo(short.MaxValue);
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 1)).IsEqualTo(10);

        harness.Send = (_, _) => ValueTask.FromResult(ReplacementProducerId());
        ProducerIdAndEpoch state = await harness.Producer.BumpEpochForRecoveryAsync(short.MaxValue, ErrorCode.OutOfOrderSequenceNumber, cancellationToken);
        await Assert.That(state.ProducerId).IsEqualTo(5678L);
        await Assert.That(accumulator.ProducerEpoch).IsEqualTo((short)0);
        await Assert.That(harness.Requests.Count).IsEqualTo(3);
    }

    private static readonly TopicPartition s_tp0 = new("test-topic", 0);
    private static readonly TopicPartition s_tp1 = new("test-topic", 1);

    private static InitProducerIdResponse ReplacementProducerId()
    {
        return new()
        {
            ErrorCode = ErrorCode.None,
            ProducerId = 5678,
            ProducerEpoch = 0
        };
    }

    /// <summary>
    /// Drives the epoch to <see cref="short.MaxValue"/> through the same local bumps a real
    /// producer performs, without touching any partition's sequence counter or the broker.
    /// </summary>
    private static async Task ExhaustEpochSpaceAsync(ProducerInitializationHarness harness, CancellationToken cancellationToken)
    {
        RecordAccumulator accumulator = harness.Producer.RecordAccumulator;
        while (accumulator.ProducerEpoch < short.MaxValue)
        {
            ValueTask<ProducerIdAndEpoch> bump = harness.Producer.BumpEpochForRecoveryAsync(accumulator.ProducerEpoch, ErrorCode.OutOfOrderSequenceNumber, cancellationToken);
            await Assert.That(bump.IsCompletedSuccessfully).IsTrue();
            await bump;
        }

        await Assert.That(harness.Requests.Count).IsEqualTo(1);
    }

    private static async Task AssertInitializedAsync(ProducerInitializationHarness harness)
    {
        await Assert.That(harness.Producer.RecordAccumulator.ProducerId).IsEqualTo(1234L);
        await Assert.That(harness.Producer.RecordAccumulator.ProducerEpoch).IsEqualTo((short)7);
        foreach ((int _, InitProducerIdRequest request) in harness.Requests)
        {
            await Assert.That(request.TransactionalId).IsNull();
            await Assert.That(request.TransactionTimeoutMs).IsEqualTo(-1);
            await Assert.That(request.ProducerId).IsEqualTo(-1L);
            await Assert.That(request.ProducerEpoch).IsEqualTo((short)-1);
        }
    }

    private static InitProducerIdResponse Success()
    {
        return ProducerInitializationHarness.Success();
    }
}
